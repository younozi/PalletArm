using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Logging;
using PalletArm.Core.Models;

namespace PalletArm.Core.Planning
{
    /// <summary>
    /// GOPT 码垛算法桥接实现（常驻 Python 推理子进程，stdin/stdout JSON 行协议）。
    /// 同时支持：
    ///   - 模式 A（PlanBatch）：批量规划箱单并生成标准 PalletScript；
    ///   - 模式 B（Plan / IPalletPlanner）：实时单箱在线规划。
    /// 模型在子进程启动时加载一次，后续单箱推理 ~10ms 级；Dispose 时优雅退出子进程。
    /// </summary>
    public sealed class GoptPalletPlanner : IBatchPalletPlanner, IDisposable
    {
        private readonly PlannerConfig _cfg;
        private readonly ILog _log;
        private readonly string _baseDir;
        private readonly object _sync = new object();
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        private Process _proc;
        private StreamWriter _stdin;
        private StreamReader _stdout;
        private readonly StringBuilder _stderrBuf = new StringBuilder();
        private bool _disposed;

        public bool IsRunning
        {
            get
            {
                lock (_sync) return _proc != null && !_proc.HasExited;
            }
        }

        public GoptPalletPlanner(PlannerConfig cfg, ILog log, string baseDir = null)
        {
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _baseDir = baseDir;
            _cfg.Validate();
        }

        /// <summary>显式预热启动 Python 推理进程（不调用也会在首次规划时懒启动）。</summary>
        public void EnsureStarted()
        {
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(GoptPalletPlanner));
                EnsureProcessStartedLocked();
            }
        }

        /// <summary>健康检查。</summary>
        public bool Ping()
        {
            lock (_sync)
            {
                if (_disposed) return false;
                EnsureProcessStartedLocked();
                var resp = SendCommandLocked(new Dictionary<string, object> { { "cmd", "ping" } }, _cfg.RequestTimeoutMs);
                return AsBool(resp, "ok") && AsBool(resp, "ready");
            }
        }

        // ---------------- 模式 B：在线逐件规划（IPalletPlanner） ----------------

        public PalletPlan Plan(PalletLayout layout, BoxSpec box, PalletPlan previous)
        {
            if (layout == null) throw new ArgumentNullException(nameof(layout));
            if (box == null) throw new ArgumentNullException(nameof(box));
            if (layout.CellMm <= 0) throw new ArgumentException("PalletLayout.CellMm 必须为正数");
            if (box.L <= 0 || box.W <= 0 || box.H <= 0)
                throw new ArgumentException(string.Format("箱子尺寸非法: ({0}, {1}, {2})", box.L, box.W, box.H));

            var container = layout.Container ?? new PalletContainer
            {
                L = _cfg.ContainerSize[0],
                W = _cfg.ContainerSize[1],
                H = _cfg.ContainerSize[2]
            };

            var placedList = new List<Dictionary<string, object>>();
            if (layout.PlacedItems != null)
            {
                foreach (var it in layout.PlacedItems)
                {
                    placedList.Add(new Dictionary<string, object>
                    {
                        { "l", it.L }, { "w", it.W }, { "h", it.H },
                        { "x1", it.X1 }, { "y1", it.Y1 }, { "z1", it.Z1 },
                        { "rot", it.Rot }
                    });
                }
            }

            var req = new Dictionary<string, object>
            {
                { "cmd", "plan_next" },
                { "container", new[] { (int)Math.Round(container.L), (int)Math.Round(container.W), (int)Math.Round(container.H) } },
                { "cellMm", layout.CellMm },
                { "units", "mm" },
                { "deterministic", _cfg.Deterministic },
                { "enableRotation", _cfg.EnableRotation },
                { "placed", placedList },
                { "box", new[] { box.L, box.W, box.H } }
            };

            Dictionary<string, object> resp;
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(GoptPalletPlanner));
                EnsureProcessStartedLocked();
                resp = SendCommandLocked(req, _cfg.RequestTimeoutMs);
            }

            if (!AsBool(resp, "ok"))
                throw new InvalidOperationException("GOPT 在线规划失败: " + AsString(resp, "error"));

            bool placed = AsBool(resp, "placed");
            var plan = new PalletPlan
            {
                Placed = placed,
                Reason = AsString(resp, "reason"),
                VolumeRatio = AsDouble(resp, "volumeRatio"),
                MaxHeight = AsInt(resp, "maxHeight"),
                ElapsedMs = AsDouble(resp, "elapsedMs")
            };

            if (placed)
            {
                var itemDict = resp["item"] as Dictionary<string, object>;
                if (itemDict == null) throw new InvalidDataException("GOPT 响应缺少 item 字段");

                var item = ParsePalletItem(itemDict);
                plan.Item = item;
                var basePose = layout.BasePose ?? new Pose();
                plan.PlacePose = PalletGrid.ItemToPlacePose(item, basePose, layout.CellMm, layout.ToolOffsetZ);
            }

            return plan;
        }

        // ---------------- 模式 A：离线批量规划（IBatchPalletPlanner） ----------------

        public BatchPlanResult PlanBatch(BatchPlanRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            var container = request.Container ?? new PalletContainer
            {
                L = _cfg.ContainerSize[0],
                W = _cfg.ContainerSize[1],
                H = _cfg.ContainerSize[2]
            };
            double cellMm = request.CellMm > 0 ? request.CellMm : _cfg.CellMm;

            var req = new Dictionary<string, object>
            {
                { "cmd", "plan_batch" },
                { "name", string.IsNullOrWhiteSpace(request.Name) ? "gopt_plan" : request.Name },
                { "container", new[] { (int)Math.Round(container.L), (int)Math.Round(container.W), (int)Math.Round(container.H) } },
                { "cellMm", cellMm },
                { "units", string.IsNullOrWhiteSpace(request.Units) ? "mm" : request.Units },
                { "deterministic", request.Deterministic ?? _cfg.Deterministic },
                { "enableRotation", request.EnableRotation ?? _cfg.EnableRotation },
                { "stopOnFull", request.StopOnFull ?? _cfg.StopBatchOnFirstUnplaceable }
            };

            if (request.Boxes != null && request.Boxes.Count > 0)
            {
                var boxesArr = new List<double[]>(request.Boxes.Count);
                foreach (var b in request.Boxes)
                    boxesArr.Add(new[] { b.L, b.W, b.H });
                req["boxes"] = boxesArr;
            }
            else if (request.GenerateCount > 0)
            {
                req["generate"] = new Dictionary<string, object>
                {
                    { "mode", string.IsNullOrWhiteSpace(request.GenerateMode) ? "random" : request.GenerateMode },
                    { "count", request.GenerateCount },
                    { "seed", request.Seed }
                };
            }
            else
            {
                throw new ArgumentException("批量规划必须提供非空 Boxes 或 GenerateCount > 0");
            }

            Dictionary<string, object> resp;
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(GoptPalletPlanner));
                EnsureProcessStartedLocked();
                resp = SendCommandLocked(req, _cfg.RequestTimeoutMs);
            }

            if (!AsBool(resp, "ok"))
                throw new InvalidOperationException("GOPT 批量规划失败: " + AsString(resp, "error"));

            var scriptDict = resp["script"] as Dictionary<string, object>;
            var statsDict = resp["stats"] as Dictionary<string, object>;
            if (scriptDict == null || statsDict == null)
                throw new InvalidDataException("GOPT 批量规划响应格式异常（缺少 script 或 stats）");

            var script = ParsePalletScript(scriptDict);
            var result = new BatchPlanResult
            {
                Script = script,
                RequestedCount = AsInt(statsDict, "requested"),
                PlacedCount = AsInt(statsDict, "placed"),
                RejectedCount = AsInt(statsDict, "rejected"),
                VolumeRatio = AsDouble(statsDict, "volumeRatio"),
                MaxHeight = AsInt(statsDict, "maxHeight"),
                ElapsedMs = AsDouble(statsDict, "elapsedMs")
            };

            if (resp.TryGetValue("rejectedItems", out var rejObj) && rejObj is IEnumerable rejEnum)
            {
                foreach (var r in rejEnum)
                {
                    if (!(r is Dictionary<string, object> rd)) continue;
                    var info = new RejectedBoxInfo
                    {
                        SourceIndex = AsInt(rd, "sourceIndex"),
                        Reason = AsString(rd, "reason")
                    };
                    if (rd.TryGetValue("box", out var bObj) && bObj is ArrayList bList && bList.Count == 3)
                    {
                        info.L = Convert.ToDouble(bList[0], CultureInfo.InvariantCulture);
                        info.W = Convert.ToDouble(bList[1], CultureInfo.InvariantCulture);
                        info.H = Convert.ToDouble(bList[2], CultureInfo.InvariantCulture);
                    }
                    result.RejectedItems.Add(info);
                }
            }

            if (script.Items.Count > 0) script.Validate();
            return result;
        }

        // ---------------- 辅助工具：箱单解析 & 剧本 JSON 导出 ----------------

        /// <summary>
        /// 解析多行箱单文本（每行 "L,W,H" 或 "L W H" 或 "L*W*H"，支持 # 注释和空行）。
        /// </summary>
        public static List<BoxSpec> ParseBoxListText(string text)
        {
            var list = new List<BoxSpec>();
            if (string.IsNullOrWhiteSpace(text)) return list;

            var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;

                // 支持 "L,W,H x 数量" 或 "L,W,H"
                int repeat = 1;
                int atIdx = line.IndexOf('@');
                if (atIdx > 0)
                {
                    var repStr = line.Substring(atIdx + 1).Trim();
                    if (!int.TryParse(repStr, out repeat) || repeat <= 0)
                        throw new FormatException(string.Format("第 {0} 行重复次数非法: {1}", i + 1, line));
                    line = line.Substring(0, atIdx).Trim();
                }

                var parts = line.Split(new[] { ',', ' ', '\t', 'x', 'X', '*', '×' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3)
                    throw new FormatException(string.Format("第 {0} 行格式应为 L,W,H（可选 @数量），实际: {1}", i + 1, lines[i]));

                double l = double.Parse(parts[0], CultureInfo.InvariantCulture);
                double w = double.Parse(parts[1], CultureInfo.InvariantCulture);
                double h = double.Parse(parts[2], CultureInfo.InvariantCulture);
                if (l <= 0 || w <= 0 || h <= 0)
                    throw new FormatException(string.Format("第 {0} 行尺寸必须大于 0: {1}", i + 1, lines[i]));

                for (int k = 0; k < repeat; k++)
                    list.Add(new BoxSpec { L = l, W = w, H = h, MassKg = -1 });
            }
            return list;
        }

        /// <summary>将 PalletScript 格式化输出为易读的标准 JSON 文件（字段名与 GOPT 剧本协议完全一致）。</summary>
        public static void SaveScriptToJson(PalletScript script, string path)
        {
            if (script == null) throw new ArgumentNullException(nameof(script));
            script.Validate();

            var sb = new StringBuilder();
            sb.AppendLine("{");
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"name\": \"{0}\",\n", EscapeJson(script.Name));
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"container\": {{ \"L\": {0}, \"W\": {1}, \"H\": {2} }},\n",
                script.Container.L, script.Container.W, script.Container.H);
            sb.AppendFormat(CultureInfo.InvariantCulture, "  \"cellMm\": {0},\n", script.CellMm);
            if (script.ParkPose != null && script.ParkPose.Length == 6)
            {
                sb.AppendFormat(CultureInfo.InvariantCulture, "  \"parkPose\": [{0}, {1}, {2}, {3}, {4}, {5}],\n",
                    script.ParkPose[0], script.ParkPose[1], script.ParkPose[2],
                    script.ParkPose[3], script.ParkPose[4], script.ParkPose[5]);
            }
            sb.AppendLine("  \"items\": [");
            for (int i = 0; i < script.Items.Count; i++)
            {
                var it = script.Items[i];
                sb.AppendFormat(CultureInfo.InvariantCulture,
                    "    {{ \"index\": {0}, \"l\": {1}, \"w\": {2}, \"h\": {3}, \"x1\": {4}, \"y1\": {5}, \"z1\": {6}, \"rot\": {7} }}",
                    it.Index, it.L, it.W, it.H, it.X1, it.Y1, it.Z1, it.Rot);
                sb.AppendLine(i < script.Items.Count - 1 ? "," : "");
            }
            sb.AppendLine("  ]");
            sb.AppendLine("}");

            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
        }

        // ---------------- 进程管理 ----------------

        private void EnsureProcessStartedLocked()
        {
            if (_proc != null && !_proc.HasExited) return;

            StopProcessLocked();

            var pythonExe = _cfg.ResolvePythonExe(_baseDir);
            var goptRepoDir = _cfg.ResolveGoptRepoDir(_baseDir);
            var checkpointPath = _cfg.ResolveCheckpointPath(_baseDir);
            var scriptPath = _cfg.ResolveServiceScriptPath(_baseDir);

            bool pythonIsPath = pythonExe.IndexOf(Path.DirectorySeparatorChar) >= 0 || pythonExe.IndexOf(Path.AltDirectorySeparatorChar) >= 0;
            if (pythonIsPath && !File.Exists(pythonExe))
                throw new FileNotFoundException("找不到 Python 解释器: " + pythonExe);
            if (!Directory.Exists(goptRepoDir))
                throw new DirectoryNotFoundException("找不到 GOPT 源码目录: " + goptRepoDir);
            if (!File.Exists(checkpointPath))
                throw new FileNotFoundException("找不到 GOPT 权重文件: " + checkpointPath);
            if (!File.Exists(scriptPath))
                throw new FileNotFoundException("找不到 GOPT 推理服务脚本: " + scriptPath);

            var psi = new ProcessStartInfo
            {
                FileName = pythonExe,
                Arguments = string.Format("-u \"{0}\" --gopt-dir \"{1}\" --checkpoint \"{2}\" --device \"{3}\"",
                    scriptPath, goptRepoDir, checkpointPath, _cfg.Device ?? "cpu"),
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = goptRepoDir
            };

            _stderrBuf.Clear();
            _proc = new Process { StartInfo = psi, EnableRaisingEvents = false };
            _proc.ErrorDataReceived += (s, e) =>
            {
                if (!string.IsNullOrEmpty(e.Data))
                {
                    lock (_stderrBuf)
                    {
                        if (_stderrBuf.Length < 4096) _stderrBuf.AppendLine(e.Data);
                    }
                    _log.Debug("[GOPT stderr] " + e.Data);
                }
            };

            _log.Info("正在启动 GOPT 推理服务（加载 PyTorch 模型）...");
            if (!_proc.Start())
                throw new InvalidOperationException("无法启动 GOPT Python 进程");

            _proc.BeginErrorReadLine();
            _stdin = new StreamWriter(_proc.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true };
            _stdout = _proc.StandardOutput;

            var readyLine = ReadLineWithTimeoutLocked(_cfg.StartupTimeoutMs, "等待 GOPT 模型加载");
            var ready = DeserializeDict(readyLine);
            if (!AsBool(ready, "ready"))
            {
                var err = AsString(ready, "error");
                StopProcessLocked();
                throw new InvalidOperationException("GOPT 推理服务初始化失败: " + err);
            }

            _log.Info(string.Format("GOPT 推理服务已就绪: device={0}, scheme={1}, k={2}",
                AsString(ready, "device"), AsString(ready, "scheme"), AsInt(ready, "kPlacement")));
        }

        private Dictionary<string, object> SendCommandLocked(Dictionary<string, object> req, int timeoutMs)
        {
            try
            {
                var line = _json.Serialize(req);
                _stdin.WriteLine(line);
                var respLine = ReadLineWithTimeoutLocked(timeoutMs, "等待 GOPT 规划响应");
                return DeserializeDict(respLine);
            }
            catch
            {
                // 若子进程异常退出，清理句柄以便下次自动重启
                if (_proc != null && _proc.HasExited) StopProcessLocked();
                throw;
            }
        }

        private string ReadLineWithTimeoutLocked(int timeoutMs, string stage)
        {
            var task = _stdout.ReadLineAsync();
            if (!task.Wait(timeoutMs))
            {
                StopProcessLocked();
                throw new TimeoutException(string.Format("{0}超时（>{1}ms），已重置 GOPT 进程", stage, timeoutMs));
            }
            var line = task.Result;
            if (line == null)
            {
                string stderr;
                lock (_stderrBuf) stderr = _stderrBuf.ToString().Trim();
                StopProcessLocked();
                throw new InvalidOperationException(stage + "时 GOPT 进程意外退出" +
                    (string.IsNullOrEmpty(stderr) ? "" : ": " + stderr));
            }
            return line;
        }

        private void StopProcessLocked()
        {
            if (_proc == null) return;
            try
            {
                if (!_proc.HasExited)
                {
                    try { _stdin?.WriteLine("{\"cmd\":\"shutdown\"}"); } catch { }
                    if (!_proc.WaitForExit(1000))
                        _proc.Kill();
                }
            }
            catch { }
            finally
            {
                try { _stdin?.Dispose(); } catch { }
                try { _proc?.Dispose(); } catch { }
                _stdin = null;
                _stdout = null;
                _proc = null;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                StopProcessLocked();
            }
        }

        // ---------------- JSON 解析工具 ----------------

        private Dictionary<string, object> DeserializeDict(string jsonLine)
        {
            var d = _json.Deserialize<Dictionary<string, object>>(jsonLine);
            if (d == null) throw new InvalidDataException("GOPT 返回了空 JSON: " + jsonLine);
            return d;
        }

        private static PalletScript ParsePalletScript(Dictionary<string, object> d)
        {
            var script = new PalletScript
            {
                Name = AsString(d, "name"),
                CellMm = AsDouble(d, "cellMm")
            };
            if (d.TryGetValue("container", out var cObj) && cObj is Dictionary<string, object> cd)
            {
                script.Container = new PalletContainer
                {
                    L = AsDouble(cd, "L"),
                    W = AsDouble(cd, "W"),
                    H = AsDouble(cd, "H")
                };
            }
            if (d.TryGetValue("items", out var iObj) && iObj is IEnumerable itemsEnum)
            {
                foreach (var x in itemsEnum)
                {
                    if (x is Dictionary<string, object> itemDict)
                        script.Items.Add(ParsePalletItem(itemDict));
                }
            }
            return script;
        }

        private static PalletItem ParsePalletItem(Dictionary<string, object> d)
        {
            return new PalletItem
            {
                Index = AsInt(d, "index"),
                L = AsDouble(d, "l"),
                W = AsDouble(d, "w"),
                H = AsDouble(d, "h"),
                X1 = AsInt(d, "x1"),
                Y1 = AsInt(d, "y1"),
                Z1 = AsInt(d, "z1"),
                Rot = AsInt(d, "rot")
            };
        }

        private static bool AsBool(Dictionary<string, object> d, string key)
            => d.TryGetValue(key, out var v) && v != null && Convert.ToBoolean(v, CultureInfo.InvariantCulture);

        private static int AsInt(Dictionary<string, object> d, string key)
            => d.TryGetValue(key, out var v) && v != null ? Convert.ToInt32(v, CultureInfo.InvariantCulture) : 0;

        private static double AsDouble(Dictionary<string, object> d, string key)
            => d.TryGetValue(key, out var v) && v != null ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : 0.0;

        private static string AsString(Dictionary<string, object> d, string key)
            => d.TryGetValue(key, out var v) && v != null ? Convert.ToString(v, CultureInfo.InvariantCulture) : "";

        private static string EscapeJson(string s)
            => (s ?? "").Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
    }
}
