using System;
using System.IO;

namespace PalletArm.Core.Config
{
    /// <summary>
    /// GOPT 码垛算法接入配置（config/planner.json）。
    /// 所有路径、默认容器格数、超时均配置化，不写死在代码里。
    /// </summary>
    public sealed class PlannerConfig
    {
        /// <summary>Python 解释器路径（推荐使用 GOPT-main\.venv\Scripts\python.exe）</summary>
        public string PythonExe = "";

        /// <summary>GOPT-main 源码根目录</summary>
        public string GoptRepoDir = "";

        /// <summary>训练好的 GOPT 权重文件（.pth）</summary>
        public string CheckpointPath = "";

        /// <summary>推理桥接脚本路径（绝对路径，或相对 exe / 仓库根的 scripts\gopt_planner_service.py）</summary>
        public string ServiceScriptPath = "scripts\\gopt_planner_service.py";

        /// <summary>推理设备：cpu 或 cuda:0</summary>
        public string Device = "cpu";

        /// <summary>默认容器/垛盘尺寸（格数 [L, W, H]）</summary>
        public int[] ContainerSize = { 10, 10, 10 };

        /// <summary>默认单格边长 mm</summary>
        public double CellMm = 100.0;

        /// <summary>确定性推理（argmax，推荐真机设为 true，保证可复现）</summary>
        public bool Deterministic = true;

        /// <summary>是否允许箱子绕 Z 轴旋转 90°（rot=0/1）</summary>
        public bool EnableRotation = true;

        /// <summary>批量规划遇到首件放不下时是否立即终止（false=跳过该件继续尝试后续箱子）</summary>
        public bool StopBatchOnFirstUnplaceable = false;

        /// <summary>Python 推理服务启动加载模型超时 ms</summary>
        public int StartupTimeoutMs = 30000;

        /// <summary>单次规划请求超时 ms</summary>
        public int RequestTimeoutMs = 30000;

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(PythonExe))
                throw new ArgumentException("planner.json: pythonExe 不能为空");
            if (string.IsNullOrWhiteSpace(GoptRepoDir))
                throw new ArgumentException("planner.json: goptRepoDir 不能为空");
            if (string.IsNullOrWhiteSpace(CheckpointPath))
                throw new ArgumentException("planner.json: checkpointPath 不能为空");
            if (string.IsNullOrWhiteSpace(ServiceScriptPath))
                throw new ArgumentException("planner.json: serviceScriptPath 不能为空");
            if (ContainerSize == null || ContainerSize.Length != 3 ||
                ContainerSize[0] <= 0 || ContainerSize[1] <= 0 || ContainerSize[2] <= 0)
                throw new ArgumentException("planner.json: containerSize 必须为 3 个正整数 [L,W,H]");
            if (CellMm <= 0)
                throw new ArgumentException("planner.json: cellMm 必须为正数");
            if (StartupTimeoutMs < 1000 || RequestTimeoutMs < 500)
                throw new ArgumentException("planner.json: 超时时间配置过小");
        }

        /// <summary>
        /// 解析推理脚本实际路径：绝对路径直接返回；相对路径优先按 exe 目录、baseDir 及向上目录查找。
        /// </summary>
        public string ResolveServiceScriptPath(string baseDir = null)
            => ResolveRelativeFile(ServiceScriptPath, baseDir);

        /// <summary>解析 GOPT 源码目录（支持绝对路径或相对 exe / config 目录的相对路径，如 ..\GOPT-main）。</summary>
        public string ResolveGoptRepoDir(string baseDir = null)
            => ResolveRelativeDirectory(GoptRepoDir, baseDir);

        /// <summary>解析模型权重路径（支持绝对路径或相对路径，如 ..\models\policy_step_best.pth）。</summary>
        public string ResolveCheckpointPath(string baseDir = null)
            => ResolveRelativeFile(CheckpointPath, baseDir);

        /// <summary>
        /// 解析 Python 解释器路径：支持绝对路径、相对路径（如 ..\GOPT-main\.venv\Scripts\python.exe），
        /// 或裸命令名（如 python / python.exe，交由系统 PATH 查找）。
        /// </summary>
        public string ResolvePythonExe(string baseDir = null)
        {
            if (string.IsNullOrWhiteSpace(PythonExe)) return PythonExe;
            if (Path.IsPathRooted(PythonExe)) return PythonExe;
            // 不含路径分隔符视为 PATH 命令名（如 "python"）
            if (PythonExe.IndexOf(Path.DirectorySeparatorChar) < 0 && PythonExe.IndexOf(Path.AltDirectorySeparatorChar) < 0)
                return PythonExe;
            return ResolveRelativeFile(PythonExe, baseDir);
        }

        private static string ResolveRelativeFile(string path, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)) return path;

            foreach (var root in EnumerateSearchRoots(baseDir))
            {
                var candidate = Path.GetFullPath(Path.Combine(root, path));
                if (File.Exists(candidate)) return candidate;
            }
            return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
        }

        private static string ResolveRelativeDirectory(string path, string baseDir)
        {
            if (string.IsNullOrWhiteSpace(path) || Path.IsPathRooted(path)) return path;

            foreach (var root in EnumerateSearchRoots(baseDir))
            {
                var candidate = Path.GetFullPath(Path.Combine(root, path));
                if (Directory.Exists(candidate)) return candidate;
            }
            return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, path));
        }

        private static System.Collections.Generic.IEnumerable<string> EnumerateSearchRoots(string baseDir)
        {
            var seen = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. 先检查直接基准目录（显式传入的 baseDir 优先，其次 exe 所在目录）
            if (!string.IsNullOrWhiteSpace(baseDir))
            {
                var full = Path.GetFullPath(baseDir);
                if (seen.Add(full)) yield return full;
            }
            if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            {
                var full = Path.GetFullPath(AppContext.BaseDirectory);
                if (seen.Add(full)) yield return full;
            }

            // 2. 再逐级向上查找（先沿 baseDir，再沿 exe 目录）
            var seeds = new[] { baseDir, AppContext.BaseDirectory };
            foreach (var s in seeds)
            {
                if (string.IsNullOrWhiteSpace(s)) continue;
                var dir = new DirectoryInfo(s).Parent;
                for (int i = 0; i < 6 && dir != null; i++)
                {
                    if (seen.Add(dir.FullName)) yield return dir.FullName;
                    dir = dir.Parent;
                }
            }
        }
    }
}
