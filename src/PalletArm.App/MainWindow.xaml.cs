using System;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using PalletArm.App.Services;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Logging;
using PalletArm.Core.Models;
using PalletArm.Core.Planning;
using PalletArm.Core.Sequencing;
using PalletArm.Mpsdk;
using PalletArm.Vision;

namespace PalletArm.App
{
    /// <summary>
    /// 主窗口：三栏（连接/状态 · 码垛任务[模式A离线批量 + 模式B在线实时] · 手动操作）+ 底部日志。
    /// 线程纪律：SDK 回调/任务线程只写数据或 Dispatcher.BeginInvoke，绝不在非 UI 线程碰控件。
    /// </summary>
    public partial class MainWindow : Window
    {
        private AppLog _log;
        private RobotConfig _robotCfg;
        private PalletConfig _palletCfg;
        private IoConfig _ioCfg;
        private PlannerConfig _plannerCfg;

        private MpsdkSession _session;
        private MpsdkRobotController _robot;
        private MpsdkIoService _io;
        private PalletTaskRunner _runner;

        private GoptPalletPlanner _planner;
        private OnlinePalletRunner _onlineRunner;
        private CancellationTokenSource _onlineCts;

        private readonly DispatcherTimer _uiTimer;   // 10Hz 状态刷新（订阅周期 1000ms，比它快只为跟手）
        private PalletScript _script;

        public MainWindow()
        {
            InitializeComponent();
            LoadAllConfigs();

            _log = new AppLog(Path.Combine(AppContext.BaseDirectory, "logs"));
            _log.Line += OnLogLine;
            _log.Info("PalletArm 启动，配置目录: " + ConfigLocator.FindConfigDirectory());

            InitPlanner();
            RebuildOnlineRunner();

            _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(100)
            };
            _uiTimer.Tick += (s, e) => RefreshStatusPanel();
            _uiTimer.Start();

            if (string.IsNullOrEmpty(PbPassword.Password) && !string.IsNullOrEmpty(_robotCfg.Password))
            {
                // 密码不回显明文，只提示"已从配置载入"
                PbPassword.Tag = _robotCfg.Password;
                PbPassword.Password = new string('●', 8);
            }
        }

        private void LoadAllConfigs()
        {
            try
            {
                _robotCfg = ConfigStore.Load<RobotConfig>(ConfigLocator.ConfigFile("robot.json"));
                _palletCfg = ConfigStore.Load<PalletConfig>(ConfigLocator.ConfigFile("pallet.json"));
                _ioCfg = ConfigStore.Load<IoConfig>(ConfigLocator.ConfigFile("io.json"));

                TbIp.Text = _robotCfg.Ip;
                TbPort.Text = _robotCfg.Port.ToString();
                SldSpeed.Value = _robotCfg.DefaultSpeedPercent;
            }
            catch (Exception ex)
            {
                _robotCfg = new RobotConfig();
                _palletCfg = new PalletConfig();
                _ioCfg = new IoConfig();
                MessageBox.Show("配置加载失败（已用默认值启动）:\n" + ex.Message, "PalletArm",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            try
            {
                _plannerCfg = ConfigStore.Load<PlannerConfig>(ConfigLocator.ConfigFile("planner.json"));
                TbBatchCL.Text = _plannerCfg.ContainerSize[0].ToString();
                TbBatchCW.Text = _plannerCfg.ContainerSize[1].ToString();
                TbBatchCH.Text = _plannerCfg.ContainerSize[2].ToString();
                TbBatchCellMm.Text = _plannerCfg.CellMm.ToString("G");

                TbOnlineCL.Text = _plannerCfg.ContainerSize[0].ToString();
                TbOnlineCW.Text = _plannerCfg.ContainerSize[1].ToString();
                TbOnlineCH.Text = _plannerCfg.ContainerSize[2].ToString();
                TbOnlineCellMm.Text = _plannerCfg.CellMm.ToString("G");
            }
            catch (Exception ex)
            {
                _plannerCfg = null;
                TbGoptStatus.Text = "GOPT 配置未加载: " + ex.Message;
                TbGoptStatus.Foreground = Brushes.DarkOrange;
            }

            var sampleVision = ConfigLocator.ConfigFile("试跑_视觉队列_示例.json");
            if (File.Exists(sampleVision)) TbVisionJsonPath.Text = sampleVision;
        }

        private void InitPlanner()
        {
            if (_plannerCfg == null)
            {
                _log.Warn("未找到有效的 config/planner.json，GOPT 算法功能暂不可用");
                return;
            }
            try
            {
                _planner = new GoptPalletPlanner(_plannerCfg, _log, ConfigLocator.FindConfigDirectory());
                TbGoptStatus.Text = "GOPT 已配置（待预热 / 首次规划自动启动）";
                TbGoptStatus.Foreground = Brushes.DarkSlateGray;
            }
            catch (Exception ex)
            {
                _planner = null;
                _log.Error("初始化 GOPT 规划器失败: " + ex.Message);
                TbGoptStatus.Text = "GOPT 初始化失败: " + ex.Message;
                TbGoptStatus.Foreground = Brushes.Red;
            }
        }

        private void RebuildOnlineRunner()
        {
            if (_planner == null) { _onlineRunner = null; return; }
            var oldItems = _onlineRunner?.Layout?.PlacedItems;
            var oldContainer = _onlineRunner?.Layout?.Container ?? new PalletContainer
            {
                L = _plannerCfg.ContainerSize[0],
                W = _plannerCfg.ContainerSize[1],
                H = _plannerCfg.ContainerSize[2]
            };
            var oldCellMm = _onlineRunner?.Layout?.CellMm ?? _plannerCfg.CellMm;

            _onlineRunner = new OnlinePalletRunner(_robot, _io, _planner, _palletCfg, _ioCfg, _log, oldContainer, oldCellMm);
            if (oldItems != null && oldItems.Count > 0)
                _onlineRunner.Layout.PlacedItems.AddRange(oldItems);

            _onlineRunner.Progress += OnOnlineProgress;
            _onlineRunner.BoxPlaced += OnOnlineBoxPlaced;
            RefreshOnlineLayoutUi();
        }

        // ---------------- 日志 ----------------

        private void OnLogLine(LogLevel level, DateTime time, string msg)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                TbLog.AppendText(string.Format("{0:HH:mm:ss.fff} [{1}] {2}\n", time, level, msg));
                if (ChkAutoScroll.IsChecked == true) TbLog.ScrollToEnd();
            }));
        }

        private void BtnExportLog_Click(object sender, RoutedEventArgs e)
        {
            var dir = _log.LogDirectory;
            if (Directory.Exists(dir)) System.Diagnostics.Process.Start("explorer.exe", dir);
        }

        // ---------------- GOPT 预热 ----------------

        private async void BtnWarmupGopt_Click(object sender, RoutedEventArgs e)
        {
            if (_planner == null)
            {
                MessageBox.Show("GOPT 规划器未配置（请检查 config/planner.json）", "PalletArm",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            try
            {
                BtnWarmupGopt.IsEnabled = false;
                TbGoptStatus.Text = "正在加载 GOPT 模型，请稍候...";
                TbGoptStatus.Foreground = Brushes.DarkBlue;
                await Task.Run(() => _planner.EnsureStarted());
                TbGoptStatus.Text = "GOPT 模型已就绪（常驻推理进程运行中）";
                TbGoptStatus.Foreground = Brushes.Green;
            }
            catch (Exception ex)
            {
                TbGoptStatus.Text = "GOPT 加载失败: " + ex.Message;
                TbGoptStatus.Foreground = Brushes.Red;
                _log.Error("GOPT 预热失败: " + ex.Message);
                MessageBox.Show("GOPT 模型加载失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { BtnWarmupGopt.IsEnabled = true; }
        }

        // ---------------- 连接 ----------------

        private async void BtnConnect_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                BtnConnect.IsEnabled = false;
                _robotCfg.Ip = TbIp.Text.Trim();
                _robotCfg.Port = int.Parse(TbPort.Text.Trim());

                // 密码优先取输入框（未改动掩码时用配置里的）
                var pwd = PbPassword.Password;
                if (string.IsNullOrEmpty(pwd) || pwd.Trim('●').Length == 0)
                    pwd = _robotCfg.Password;
                else
                    _robotCfg.Password = pwd;

                _robotCfg.Validate();

                await Task.Run(() =>
                {
                    _session = new MpsdkSession(_robotCfg, _log);
                    _robot = new MpsdkRobotController(_session, _robotCfg, _log);
                    _io = new MpsdkIoService(_session, _log);
                    _robot.Connect();
                });

                _robot.StateChanged += OnRobotStateChanged;
                CreateRunnerIfNeeded();
                RebuildOnlineRunner();

                TbConnState.Text = string.Format("已连接 {0}:{1}", _robotCfg.Ip, _robotCfg.Port);
                TbConnState.Foreground = Brushes.Green;
                _log.Info(LogRedact.Mask(_robotCfg.Password, "连接成功（密码已脱敏）"));
            }
            catch (Exception ex)
            {
                TbConnState.Text = "连接失败";
                TbConnState.Foreground = Brushes.Red;
                _log.Error("连接失败: " + ex.Message);
                MessageBox.Show("连接失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
                CleanupSession();
            }
            finally { BtnConnect.IsEnabled = true; }
        }

        private void BtnDisconnect_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_robot != null) _robot.StateChanged -= OnRobotStateChanged;
                Task.Run(() =>
                {
                    _robot?.Disconnect();
                    _session?.Dispose();
                }).Wait(15000);
                _log.Info("已断开");
            }
            catch (Exception ex) { _log.Warn("断开异常: " + ex.Message); }
            finally
            {
                CleanupSession();
                RebuildOnlineRunner();
                TbConnState.Text = "未连接";
                TbConnState.Foreground = Brushes.Gray;
            }
        }

        private void CleanupSession()
        {
            _runner = null;
            _robot?.Dispose();
            _robot = null;
            _io = null;
            _session = null;
        }

        // ---------------- 状态刷新（10Hz） ----------------

        private void RefreshStatusPanel()
        {
            if (_robot == null) return;
            var st = _robot.State;

            LedServo.Fill = st.ServoOn ? Brushes.LimeGreen : Brushes.Gray;
            LedMoving.Fill = st.Moving ? Brushes.Orange : Brushes.Gray;
            LedEstop.Fill = st.EmergencyStop ? Brushes.Red : Brushes.Gray;
            LedAlarm.Fill = st.AlarmCode != 0 ? Brushes.Red : Brushes.Gray;

            var p = st.CurrentPose;
            TbPose.Text = string.Format("X={0,8:F2}  Y={1,8:F2}  Z={2,8:F2}\nR={3,8:F2}  P={4,8:F2}  W={5,8:F2}",
                p.X, p.Y, p.Z, p.Roll, p.Pitch, p.Yaw);
            // 查询模式无关节角数据源（SDK 仅提供位姿同步查询），显示占位说明
            TbJoints.Text = st.JointDeg == null || st.JointDeg.Length == 0
                ? "J: --（查询模式无关节角数据）"
                : "J: " + string.Join(", ", Array.ConvertAll(truncate(st.JointDeg), d => d.ToString("F2")));

            TbAlarmText.Text = st.AlarmCode != 0
                ? string.Format("报警 0x{0:X}: {1}", st.AlarmCode, st.AlarmText)
                : "";
        }

        private static double[] truncate(double[] a)
        {
            if (a == null || a.Length == 0) return new double[0];
            var r = new double[Math.Min(6, a.Length)];
            Array.Copy(a, r, r.Length);
            return r;
        }

        private void OnRobotStateChanged(object sender, RobotState st)
        {
            // 状态来自 SDK 回调线程；面板刷新走 10Hz 定时器即可，这里不直接碰控件
        }

        // ---------------- 模式 A：GOPT 批量规划 + 离线剧本任务 ----------------

        private async void BtnGoptBatchPlan_Click(object sender, RoutedEventArgs e)
        {
            if (_planner == null)
            {
                MessageBox.Show("GOPT 规划器未配置（请检查 config/planner.json）", "PalletArm",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            try
            {
                var cl = (int)ParseD(TbBatchCL.Text);
                var cw = (int)ParseD(TbBatchCW.Text);
                var ch = (int)ParseD(TbBatchCH.Text);
                var cellMm = ParseD(TbBatchCellMm.Text);
                var unitItem = (CbBatchUnits.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "格";
                var units = unitItem == "mm" ? "mm" : "grid";
                var autoGen = ChkBatchAutoGen.IsChecked == true;

                var req = new BatchPlanRequest
                {
                    Name = "gopt_batch_" + DateTime.Now.ToString("yyyyMMdd_HHmmss"),
                    Container = new PalletContainer { L = cl, W = cw, H = ch },
                    CellMm = cellMm,
                    Units = units
                };

                if (autoGen)
                {
                    req.GenerateMode = (CbBatchGenMode.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "random";
                    req.GenerateCount = (int)ParseD(TbBatchGenCount.Text);
                    req.Seed = (int)ParseD(TbBatchGenSeed.Text);
                }
                else
                {
                    req.Boxes = GoptPalletPlanner.ParseBoxListText(TbBatchBoxes.Text);
                    if (req.Boxes.Count == 0)
                        throw new InvalidOperationException("请至少输入一行箱子尺寸，或勾选「自动生成测试箱单」");
                }

                BtnGoptBatchPlan.IsEnabled = false;
                TbBatchSummary.Text = "正在调用 GOPT 规划，请稍候...";

                var res = await Task.Run(() => _planner.PlanBatch(req));

                TbGoptStatus.Text = "GOPT 模型已就绪（常驻推理进程运行中）";
                TbGoptStatus.Foreground = Brushes.Green;

                if (res.PlacedCount == 0)
                {
                    TbBatchSummary.Text = string.Format("规划完成但无可放置件（请求 {0} 件全部被拒绝）", res.RequestedCount);
                    TbBatchPreview.Text = "";
                    return;
                }

                _script = res.Script;
                if (_runner != null) _runner.LoadScript(_script);

                TbScriptFile.Text = string.Format("{0}（{1} 件，cellMm={2}）", _script.Name, _script.Items.Count, _script.CellMm);
                TbBatchSummary.Text = string.Format(
                    "规划成功：放置 {0}/{1} 件（跳过 {2} 件）| 空间利用率 {3:P1} | 最高 {4} 格 | 耗时 {5:F1} ms",
                    res.PlacedCount, res.RequestedCount, res.RejectedCount, res.VolumeRatio, res.MaxHeight, res.ElapsedMs);

                var basePose = new Pose(_palletCfg.BasePose[0], _palletCfg.BasePose[1], _palletCfg.BasePose[2],
                                        _palletCfg.BasePose[3], _palletCfg.BasePose[4], _palletCfg.BasePose[5]);
                var sb = new StringBuilder();
                foreach (var it in _script.Items)
                {
                    var pose = PalletGrid.ItemToPlacePose(it, basePose, _script.CellMm, _palletCfg.ToolOffsetZ);
                    sb.AppendFormat("#{0,-2} 尺寸=({1},{2},{3}) 格位=({4},{5},{6}) rot={7} -> X={8:F1} Y={9:F1} Z={10:F1} Yaw={11:F1}\n",
                        it.Index, it.L, it.W, it.H, it.X1, it.Y1, it.Z1, it.Rot, pose.X, pose.Y, pose.Z, pose.Yaw);
                }
                TbBatchPreview.Text = sb.ToString();

                _log.Info(string.Format("【GOPT批量规划】生成剧本 {0}：{1}/{2} 件，利用率 {3:P1}，耗时 {4:F1}ms",
                    _script.Name, res.PlacedCount, res.RequestedCount, res.VolumeRatio, res.ElapsedMs));
            }
            catch (Exception ex)
            {
                TbBatchSummary.Text = "规划失败: " + ex.Message;
                _log.Error("GOPT 批量规划失败: " + ex.Message);
                MessageBox.Show("GOPT 批量规划失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { BtnGoptBatchPlan.IsEnabled = true; }
        }

        private void BtnSaveScript_Click(object sender, RoutedEventArgs e)
        {
            if (_script == null)
            {
                MessageBox.Show("当前没有可保存的剧本（请先执行 GOPT 规划或载入剧本）", "PalletArm");
                return;
            }
            var dlg = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "剧本 JSON (*.json)|*.json",
                InitialDirectory = ConfigLocator.FindConfigDirectory(),
                FileName = (_script.Name ?? "gopt_plan") + ".json"
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                GoptPalletPlanner.SaveScriptToJson(_script, dlg.FileName);
                _log.Info("剧本已保存: " + dlg.FileName);
                MessageBox.Show("剧本已保存至:\n" + dlg.FileName, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("保存剧本失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void CreateRunnerIfNeeded()
        {
            if (_runner != null || _robot == null || _io == null) return;
            _runner = new PalletTaskRunner(_robot, _io, _palletCfg, _ioCfg, _log);
            _runner.Progress += OnTaskProgress;
            _runner.Finished += OnTaskFinished;
            _runner.StateChanged += (s, state) => Dispatcher.BeginInvoke(new Action(() =>
                TbTaskInfo.Text = "状态: " + state + "   进度: " + _runner.Stats.DoneCount + "/" + (_script?.Items.Count ?? 0)));
        }

        private void OnTaskProgress(object sender, TaskProgressEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                PrgTask.Maximum = Math.Max(1, e.Total);
                PrgTask.Value = e.Done;
                TbTaskInfo.Text = string.Format("状态: {0}   进度: {1}/{2}", _runner.State, e.Done, e.Total);
                TbCurrentItem.Text = string.Format("件 {0}/{1}  l={2} w={3} h={4} 格位=({5},{6},{7}) rot={8}",
                    e.Done + 1, e.Total, e.CurrentItem.L, e.CurrentItem.W, e.CurrentItem.H,
                    e.CurrentItem.X1, e.CurrentItem.Y1, e.CurrentItem.Z1, e.CurrentItem.Rot);
                TbPlacePose.Text = "落点位姿: " + e.PlacePose;
                TbCurrentStep.Text = "步骤: " + e.StepName;
            }));
        }

        private void OnTaskFinished(object sender, string msg)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var s = _runner.Stats;
                TbCycle.Text = string.Format("节拍: 上件 {0:F0} ms   平均 {1:F0} ms   最大 {2:F0} ms   预计剩余 {3:F0} ms",
                    s.LastItemMs, s.AverageMs, s.MaxMs, s.EtaMs);
                MessageBox.Show(msg + string.Format("\n完成 {0} 件", s.DoneCount), "码垛任务",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }));
        }

        private void BtnLoadScript_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "剧本 JSON (*.json)|*.json",
                InitialDirectory = ConfigLocator.FindConfigDirectory()
            };
            if (dlg.ShowDialog() != true) return;
            try
            {
                _script = PalletScript.LoadFromJsonFile(dlg.FileName);
                TbScriptFile.Text = string.Format("{0}（{1} 件，cellMm={2}）", _script.Name, _script.Items.Count, _script.CellMm);
                _log.Info(string.Format("剧本载入成功: {0}，共 {1} 件", _script.Name, _script.Items.Count));
                if (_runner != null) _runner.LoadScript(_script);
            }
            catch (Exception ex)
            {
                MessageBox.Show("剧本载入失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void BtnStart_Click(object sender, RoutedEventArgs e)
        {
            if (_runner == null) { MessageBox.Show("请先连接控制器", "PalletArm"); return; }
            if (_script == null) { MessageBox.Show("请先载入或用 GOPT 生成剧本", "PalletArm"); return; }
            try { _runner.LoadScript(_script); _runner.Start(); }
            catch (Exception ex) { MessageBox.Show("启动失败:\n" + ex.Message, "PalletArm"); }
        }

        private void BtnPause_Click(object sender, RoutedEventArgs e) => _runner?.Pause();
        private void BtnResume_Click(object sender, RoutedEventArgs e) => _runner?.Resume();

        private void BtnStopTask_Click(object sender, RoutedEventArgs e)
        {
            try { _runner?.Stop(); }
            catch (Exception ex) { _log.Error("停止任务失败: " + ex.Message); }
        }

        // ---------------- 模式 B：在线实时逐件码垛 ----------------

        private BoxSpec ReadOnlineBoxSpecMm()
        {
            double l = ParseD(TbOnlineBoxL.Text);
            double w = ParseD(TbOnlineBoxW.Text);
            double h = ParseD(TbOnlineBoxH.Text);
            double cellMm = ParseD(TbOnlineCellMm.Text);
            var unit = (CbOnlineUnits.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "mm";
            if (unit == "格")
            {
                l *= cellMm;
                w *= cellMm;
                h *= cellMm;
            }
            return new BoxSpec { L = l, W = w, H = h, MassKg = -1 };
        }

        private void RefreshOnlineLayoutUi()
        {
            if (_onlineRunner?.Layout == null) return;
            var layout = _onlineRunner.Layout;
            TbOnlineStatus.Text = string.Format("已码: {0} 件   空间利用率: {1:P1}   最高层: {2} 格",
                layout.PlacedItems.Count, layout.ComputeVolumeRatio(), layout.ComputeMaxHeight());

            var sb = new StringBuilder();
            foreach (var it in layout.PlacedItems)
            {
                var p = PalletGrid.ItemToPlacePose(it, layout.BasePose, layout.CellMm, layout.ToolOffsetZ);
                sb.AppendFormat("#{0,-2} l={1} w={2} h={3} 格位=({4},{5},{6}) rot={7} -> X={8:F1} Y={9:F1} Z={10:F1} Yaw={11:F1}\n",
                    it.Index, it.L, it.W, it.H, it.X1, it.Y1, it.Z1, it.Rot, p.X, p.Y, p.Z, p.Yaw);
            }
            TbOnlineHistory.Text = sb.ToString();
        }

        private void OnOnlineProgress(object sender, OnlineProgressEventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var it = e.Plan.Item;
                TbCurrentItem.Text = string.Format("[在线] 第 {0} 件  l={1} w={2} h={3} 格位=({4},{5},{6}) rot={7}",
                    it.Index, it.L, it.W, it.H, it.X1, it.Y1, it.Z1, it.Rot);
                TbPlacePose.Text = "落点位姿: " + e.Plan.PlacePose;
                TbCurrentStep.Text = "步骤: " + e.StepName;
            }));
        }

        private void OnOnlineBoxPlaced(object sender, PalletPlan plan)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                RefreshOnlineLayoutUi();
                var it = plan.Item;
                TbCurrentItem.Text = string.Format("[在线完成] 第 {0} 件  l={1} w={2} h={3} 格位=({4},{5},{6}) rot={7}（推理 {8:F1}ms）",
                    it.Index, it.L, it.W, it.H, it.X1, it.Y1, it.Z1, it.Rot, plan.ElapsedMs);
                TbPlacePose.Text = "落点位姿: " + plan.PlacePose;
                TbCurrentStep.Text = "步骤: 已落位";
            }));
        }

        private void BtnOnlineReset_Click(object sender, RoutedEventArgs e)
        {
            if (_onlineRunner == null) { MessageBox.Show("GOPT 规划器未配置", "PalletArm"); return; }
            try
            {
                var container = new PalletContainer
                {
                    L = (int)ParseD(TbOnlineCL.Text),
                    W = (int)ParseD(TbOnlineCW.Text),
                    H = (int)ParseD(TbOnlineCH.Text)
                };
                var cellMm = ParseD(TbOnlineCellMm.Text);
                _onlineRunner.ResetLayout(container, cellMm);
                RefreshOnlineLayoutUi();
            }
            catch (Exception ex)
            {
                MessageBox.Show("重置新垛失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private async void BtnOnlineDryRun_Click(object sender, RoutedEventArgs e)
        {
            if (_onlineRunner == null) { MessageBox.Show("GOPT 规划器未配置", "PalletArm"); return; }
            try
            {
                var box = ReadOnlineBoxSpecMm();
                var commit = ChkDryRunCommit.IsChecked == true;
                BtnOnlineDryRun.IsEnabled = false;

                var plan = await Task.Run(() => _onlineRunner.PlanNextOnly(box, commit));
                TbGoptStatus.Text = "GOPT 模型已就绪（常驻推理进程运行中）";
                TbGoptStatus.Foreground = Brushes.Green;

                if (!plan.Placed)
                {
                    TbCurrentStep.Text = "试算结果: 无法摆放 — " + plan.Reason;
                    MessageBox.Show("当前垛盘无法放下该箱:\n" + plan.Reason, "在线试算", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var it = plan.Item;
                TbCurrentItem.Text = string.Format("[试算{0}] 第 {1} 件  l={2} w={3} h={4} 格位=({5},{6},{7}) rot={8}（{9:F1}ms）",
                    commit ? "+已入模拟垛" : "", it.Index, it.L, it.W, it.H, it.X1, it.Y1, it.Z1, it.Rot, plan.ElapsedMs);
                TbPlacePose.Text = "落点位姿: " + plan.PlacePose;
                TbCurrentStep.Text = "步骤: 仅试算（未驱动机械臂）";
                if (!commit) RefreshOnlineLayoutUi();
            }
            catch (Exception ex)
            {
                _log.Error("在线试算失败: " + ex.Message);
                MessageBox.Show("在线试算失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { BtnOnlineDryRun.IsEnabled = true; }
        }

        private async void BtnOnlineExecuteOne_Click(object sender, RoutedEventArgs e)
        {
            if (_onlineRunner == null) { MessageBox.Show("GOPT 规划器未配置", "PalletArm"); return; }
            if (_robot == null || !_robot.IsConnected)
            {
                MessageBox.Show("请先连接控制器（离线演示可使用「仅试算落点」）", "PalletArm");
                return;
            }
            try
            {
                var box = ReadOnlineBoxSpecMm();
                BtnOnlineExecuteOne.IsEnabled = false;
                var plan = await Task.Run(() => _onlineRunner.ExecuteOneBox(box));
                if (!plan.Placed)
                {
                    MessageBox.Show("本件无法摆放:\n" + plan.Reason, "在线码垛", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            }
            catch (Exception ex)
            {
                _log.Error("在线单件执行失败: " + ex.Message);
                MessageBox.Show("在线单件执行失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { BtnOnlineExecuteOne.IsEnabled = true; }
        }

        private void BtnBrowseVision_Click(object sender, RoutedEventArgs e)
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "视觉箱单 JSON (*.json)|*.json",
                InitialDirectory = ConfigLocator.FindConfigDirectory()
            };
            if (dlg.ShowDialog() == true)
                TbVisionJsonPath.Text = dlg.FileName;
        }

        private async void BtnOnlineRunVision_Click(object sender, RoutedEventArgs e)
        {
            if (_onlineRunner == null) { MessageBox.Show("GOPT 规划器未配置", "PalletArm"); return; }
            if (_robot == null || !_robot.IsConnected) { MessageBox.Show("请先连接控制器", "PalletArm"); return; }
            var path = TbVisionJsonPath.Text?.Trim();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                MessageBox.Show("请选择有效的视觉箱单 JSON 文件", "PalletArm");
                return;
            }

            try
            {
                BtnOnlineRunVision.IsEnabled = false;
                _onlineCts?.Cancel();
                _onlineCts = new CancellationTokenSource();
                var vision = new ManualVisionSource(path);
                int placed = await Task.Run(() => _onlineRunner.RunFromVisionAsync(vision, _onlineCts.Token));
                MessageBox.Show(string.Format("视觉队列在线码垛结束，本次成功码放 {0} 件", placed),
                    "在线码垛", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (OperationCanceledException)
            {
                _log.Warn("视觉队列在线码垛已停止");
            }
            catch (Exception ex)
            {
                _log.Error("视觉队列在线码垛失败: " + ex.Message);
                MessageBox.Show("视觉队列在线码垛失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally { BtnOnlineRunVision.IsEnabled = true; }
        }

        private void BtnOnlineStop_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _onlineCts?.Cancel();
                _onlineRunner?.Stop();
                _log.Warn("已请求停止在线码垛任务");
            }
            catch (Exception ex) { _log.Error("停止在线任务失败: " + ex.Message); }
        }

        // ---------------- 伺服 / 报警 / 原点 / 速度 ----------------

        private void RunBg(Action action, string what)
        {
            Task.Run(() =>
            {
                try { action(); }
                catch (Exception ex)
                {
                    _log.Error(what + " 失败: " + ex.Message);
                    Dispatcher.BeginInvoke(new Action(() =>
                        MessageBox.Show(what + " 失败:\n" + ex.Message, "PalletArm", MessageBoxButton.OK, MessageBoxImage.Error)));
                }
            });
        }

        private void BtnServoOn_Click(object sender, RoutedEventArgs e) => RunBg(() => _robot.EnableServo(), "上电");
        private void BtnServoOff_Click(object sender, RoutedEventArgs e) => RunBg(() => _robot.DisableServo(), "下电");
        private void BtnResetAlarm_Click(object sender, RoutedEventArgs e) => RunBg(() => _robot.ResetAlarms(), "消警");

        private void BtnHome_Click(object sender, RoutedEventArgs e)
        {
            RunBg(() => _robot.MoveJoints(_palletCfg.HomeJoints, _robotCfg.MoveTimeoutMs), "回原点");
        }

        private void SldSpeed_ValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
        {
            if (TbSpeed != null) TbSpeed.Text = "全局速度: " + (int)e.NewValue + "%";
            if (_robot != null && _robot.IsConnected)
                RunBg(() => _robot.SetSpeedPercent((int)e.NewValue), "设置速度");
        }

        // ---------------- 手动运动 ----------------

        private Core.Geometry.Pose ReadPoseFromUi()
        {
            return new Core.Geometry.Pose(
                ParseD(TbPx.Text), ParseD(TbPy.Text), ParseD(TbPz.Text),
                ParseD(TbPr.Text), ParseD(TbPp.Text), ParseD(TbPw.Text));
        }

        private static double ParseD(string s)
        {
            double v;
            if (!double.TryParse(s?.Trim(), out v)) throw new FormatException("数值非法: " + s);
            return v;
        }

        private void BtnMovl_Click(object sender, RoutedEventArgs e)
        {
            var p = ReadPoseFromUi();
            _palletCfg.SafeZone.EnsureInside(p, "手动MOVL");
            RunBg(() => _robot.MoveTo(p, RobotMotionType.Linear, _palletCfg.PlaceSpeedMmS, 0, _robotCfg.MoveTimeoutMs), "MOVL");
        }

        private void BtnMovj_Click(object sender, RoutedEventArgs e)
        {
            var p = ReadPoseFromUi();
            _palletCfg.SafeZone.EnsureInside(p, "手动MOVJ");
            RunBg(() => _robot.MoveTo(p, RobotMotionType.Joint, 0, _palletCfg.ApproachBlendRadiusMm, _robotCfg.MoveTimeoutMs), "MOVJ");
        }

        private void BtnMoveJoints_Click(object sender, RoutedEventArgs e)
        {
            var j = new[] { ParseD(TbJ1.Text), ParseD(TbJ2.Text), ParseD(TbJ3.Text), ParseD(TbJ4.Text), ParseD(TbJ5.Text), ParseD(TbJ6.Text) };
            RunBg(() => _robot.MoveJoints(j, _robotCfg.MoveTimeoutMs), "关节运动");
        }

        /// <summary>
        /// 一键同步软限位到控制器：J1 关节软极限 + X/Y/Z 空间软限位取自 pallet.json
        /// （j1SoftLimitDeg + safeZone）；其余轴/空间 R/P/W 分量保持控制器现值不动。
        /// 前置：已连接且已取得控制权、机器人静止。写入后 SDK 侧回读校验。
        /// </summary>
        private void BtnSyncSoftLimit_Click(object sender, RoutedEventArgs e)
        {
            RunBg(() =>
            {
                var cur = _robot.GetSoftLimits();
                _log.Info(string.Format(
                    "【软限位】控制器当前: J1[{0:F2},{1:F2}] X[{2:F1},{3:F1}] Y[{4:F1},{5:F1}] Z[{6:F1},{7:F1}]",
                    cur.JntMin[0], cur.JntMax[0],
                    cur.SpaceMin[0], cur.SpaceMax[0],
                    cur.SpaceMin[1], cur.SpaceMax[1],
                    cur.SpaceMin[2], cur.SpaceMax[2]));

                var target = cur.Clone();
                target.JntMin[0] = _palletCfg.J1SoftLimitDeg[0];
                target.JntMax[0] = _palletCfg.J1SoftLimitDeg[1];
                var z = _palletCfg.SafeZone;
                target.SpaceMin[0] = z.XMin; target.SpaceMax[0] = z.XMax;
                target.SpaceMin[1] = z.YMin; target.SpaceMax[1] = z.YMax;
                target.SpaceMin[2] = z.ZMin; target.SpaceMax[2] = z.ZMax;

                _robot.SetSoftLimits(target);
                _log.Info(string.Format(
                    "【软限位】已写入并回读校验一致: J1[{0:F1},{1:F1}]deg X[{2:F0},{3:F0}] Y[{4:F0},{5:F0}] Z[{6:F0},{7:F0}]mm",
                    target.JntMin[0], target.JntMax[0],
                    target.SpaceMin[0], target.SpaceMax[0],
                    target.SpaceMin[1], target.SpaceMax[1],
                    target.SpaceMin[2], target.SpaceMax[2]));
            }, "同步软限位");
        }

        private void BtnMagnetOn_Click(object sender, RoutedEventArgs e) => RunBg(() =>
        {
            if (!_palletCfg.MagnetIoEnabled) throw new InvalidOperationException("磁吸未启用（pallet.json magnetIoEnabled=false，硬件未接时不允许写 IO）");
            _io.WriteOutput(_ioCfg.DoMagnet, true);
        }, "磁吸ON");

        private void BtnMagnetOff_Click(object sender, RoutedEventArgs e) => RunBg(() =>
        {
            if (!_palletCfg.MagnetIoEnabled) throw new InvalidOperationException("磁吸未启用（pallet.json magnetIoEnabled=false，硬件未接时不允许写 IO）");
            _io.WriteOutput(_ioCfg.DoMagnet, false);
        }, "磁吸OFF");

        private void BtnEstop_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                _onlineCts?.Cancel();
                _onlineRunner?.Stop();
                _runner?.Stop();                                 // 剧本任务也纳入急停链
                _robot?.Stop();
                _log.Warn("【急停】已触发：任务停止 + 停机链（统一停止→规划停止→软急停→验证/下电兜底）");
                // 提示：软件急停 ≠ 硬件急停回路。安全验收以现场急停回路为准。
            }
            catch (Exception ex)
            {
                _log.Error("急停指令失败: " + ex.Message);
            }
        }

        protected override void OnClosed(EventArgs e)
        {
            try
            {
                _onlineCts?.Cancel();
                _onlineRunner?.Stop();
                _runner?.Stop();
                _planner?.Dispose();   // 退出常驻 GOPT Python 子进程，防孤儿进程
                _robot?.Disconnect();
                _session?.Dispose();   // 逆序幂等收尾在 MpsdkSession.Dispose 内
            }
            catch { }
            base.OnClosed(e);
        }
    }
}
