using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Logging;
using PalletArm.Core.Models;

namespace PalletArm.Core.Sequencing
{
    /// <summary>模式 B（在线逐件码垛）步骤进度事件参数</summary>
    public sealed class OnlineProgressEventArgs : EventArgs
    {
        public int PlacedCount;
        public PalletPlan Plan;
        public string StepName = "";
        public double VolumeRatio;
        public int MaxHeight;
    }

    /// <summary>
    /// 模式 B（在线逐件码垛）执行器：
    /// 维护实时 PalletLayout，每收到一个新箱（手动输入或 IVisionSource 视觉采集），
    /// 实时调用 IPalletPlanner.Plan → 安全区校验 → PickPlaceSequencer 完整八段动作 → 成功后提交布局。
    /// </summary>
    public sealed class OnlinePalletRunner
    {
        private readonly IRobotController _robot;
        private readonly IIoService _io;
        private readonly IPalletPlanner _planner;
        private readonly PalletConfig _palletCfg;
        private readonly IoConfig _ioCfg;
        private readonly ILog _log;
        private readonly PickPlaceSequencer _sequencer;

        private volatile bool _stopRequested;
        private PalletPlan _lastPlan;

        public PalletLayout Layout { get; private set; }
        public bool IsBusy { get; private set; }

        public event EventHandler<OnlineProgressEventArgs> Progress;
        public event EventHandler<PalletPlan> BoxPlaced;

        public OnlinePalletRunner(
            IRobotController robot,
            IIoService io,
            IPalletPlanner planner,
            PalletConfig palletCfg,
            IoConfig ioCfg,
            ILog log,
            PalletContainer container = null,
            double cellMm = 100.0)
        {
            _robot = robot;       // 允许为 null（仅调用 PlanNextOnly 离线试算时）
            _io = io;
            _planner = planner ?? throw new ArgumentNullException(nameof(planner));
            _palletCfg = palletCfg ?? throw new ArgumentNullException(nameof(palletCfg));
            _ioCfg = ioCfg ?? throw new ArgumentNullException(nameof(ioCfg));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _sequencer = new PickPlaceSequencer(palletCfg, ioCfg);

            ResetLayout(container ?? new PalletContainer { L = 10, W = 10, H = 10 }, cellMm);
        }

        /// <summary>重置垛盘状态（开启新垛）</summary>
        public void ResetLayout(PalletContainer container, double cellMm)
        {
            if (IsBusy) throw new InvalidOperationException("在线码垛执行中，无法重置垛盘");
            var a = _palletCfg.BasePose;
            Layout = new PalletLayout
            {
                BasePose = new Pose(a[0], a[1], a[2], a[3], a[4], a[5]),
                Container = container ?? new PalletContainer { L = 10, W = 10, H = 10 },
                CellMm = cellMm > 0 ? cellMm : 100.0,
                ToolOffsetZ = _palletCfg.ToolOffsetZ,
                PlacedItems = new List<PalletItem>()
            };
            _lastPlan = null;
            _log.Info(string.Format("在线垛盘已重置: {0}x{1}x{2} 格，cellMm={3}",
                Layout.Container.L, Layout.Container.W, Layout.Container.H, Layout.CellMm));
        }

        /// <summary>
        /// 仅试算下一件放料位姿（不驱动机械臂，也不写入 Layout；commitToLayout=true 时可模拟码放推进）。
        /// </summary>
        public PalletPlan PlanNextOnly(BoxSpec box, bool commitToLayout = false)
        {
            var plan = _planner.Plan(Layout, box, _lastPlan);
            if (plan.Placed && commitToLayout)
            {
                Layout.PlacedItems.Add(plan.Item);
                _lastPlan = plan;
                BoxPlaced?.Invoke(this, plan);
            }
            return plan;
        }

        /// <summary>
        /// 执行单件在线规划 + 八段取放。
        /// 仅在物理放料完成后提交到 Layout.PlacedItems，确保中途停止/异常不污染垛盘状态。
        /// </summary>
        public PalletPlan ExecuteOneBox(BoxSpec box, Pose pickPoseOverride = null)
        {
            if (_robot == null || _io == null)
                throw new InvalidOperationException("尚未连接机器人控制器，无法执行运动（可先使用「仅试算落点」）");
            if (box == null) throw new ArgumentNullException(nameof(box));

            _stopRequested = false;
            IsBusy = true;
            try
            {
                var plan = _planner.Plan(Layout, box, _lastPlan);
                if (!plan.Placed)
                {
                    _log.Warn("【在线规划】本件无法摆放: " + plan.Reason);
                    return plan;
                }

                var pickPose = pickPoseOverride ?? new Pose(
                    _palletCfg.PickPose[0], _palletCfg.PickPose[1], _palletCfg.PickPose[2],
                    _palletCfg.PickPose[3], _palletCfg.PickPose[4], _palletCfg.PickPose[5]);
                var placePose = plan.PlacePose;

                // 软件安全区校验：与 PalletTaskRunner 保持完全一致的四点防撞纪律
                var up = _palletCfg.ApproachUpMm;
                var tag = "在线件" + plan.Item.Index;
                _palletCfg.SafeZone.EnsureInside(pickPose, "取料点(" + tag + ")");
                _palletCfg.SafeZone.EnsureInside(pickPose.WithZOffset(up), "取料点上方(" + tag + ")");
                _palletCfg.SafeZone.EnsureInside(placePose, "放料点(" + tag + ")");
                _palletCfg.SafeZone.EnsureInside(placePose.WithZOffset(up), "放料点上方(" + tag + ")");

                _robot.SetSpeedPercent(_palletCfg.TaskSpeedPercent);

                var steps = _sequencer.BuildPickPlace(pickPose, placePose);
                for (int s = 0; s < steps.Count; s++)
                {
                    if (_stopRequested)
                        throw new OperationCanceledException("在线码垛任务已被停止");

                    Progress?.Invoke(this, new OnlineProgressEventArgs
                    {
                        PlacedCount = Layout.PlacedItems.Count,
                        Plan = plan,
                        StepName = steps[s].Name,
                        VolumeRatio = Layout.ComputeVolumeRatio(),
                        MaxHeight = Layout.ComputeMaxHeight()
                    });

                    ExecuteStep(steps[s]);
                }

                if (_stopRequested)
                    throw new OperationCanceledException("在线码垛任务已被停止");

                Layout.PlacedItems.Add(plan.Item);
                _lastPlan = plan;
                plan.VolumeRatio = Layout.ComputeVolumeRatio();
                plan.MaxHeight = Layout.ComputeMaxHeight();

                _log.Info(string.Format("【在线码垛】第 {0} 件完成: l={1} w={2} h={3} -> ({4},{5},{6}) rot={7}，利用率 {8:P1}",
                    plan.Item.Index, plan.Item.L, plan.Item.W, plan.Item.H,
                    plan.Item.X1, plan.Item.Y1, plan.Item.Z1, plan.Item.Rot, plan.VolumeRatio));

                BoxPlaced?.Invoke(this, plan);
                return plan;
            }
            finally
            {
                IsBusy = false;
            }
        }

        /// <summary>
        /// 连续消费视觉源（如 ManualVisionSource）返回的所有检测箱子，逐件在线规划并码放。
        /// </summary>
        public async Task<int> RunFromVisionAsync(IVisionSource vision, CancellationToken ct)
        {
            if (vision == null) throw new ArgumentNullException(nameof(vision));
            var detected = await vision.CaptureAsync(ct).ConfigureAwait(false);
            if (detected == null || detected.Count == 0)
            {
                _log.Warn("视觉源未检测到任何箱子: " + vision.Name);
                return 0;
            }

            _log.Info(string.Format("视觉源 [{0}] 检测到 {1} 个箱子，开始在线逐件码垛", vision.Name, detected.Count));
            int placedCount = 0;
            for (int i = 0; i < detected.Count; i++)
            {
                if (ct.IsCancellationRequested || _stopRequested) break;
                var d = detected[i];
                var spec = new BoxSpec { L = d.SizeLwh.X, W = d.SizeLwh.Y, H = d.SizeLwh.Z, MassKg = -1 };
                var plan = ExecuteOneBox(spec, d.Pose);
                if (plan.Placed) placedCount++;
            }
            return placedCount;
        }

        public void Stop()
        {
            _stopRequested = true;
            try { _robot?.Stop(); } catch { }
        }

        private void ExecuteStep(MotionStep step)
        {
            _log.Debug(step.Describe());
            switch (step.Kind)
            {
                case StepKind.Move:
                    _robot.MoveTo(step.Target, step.Motion, 0, step.BlendRadiusMm, _palletCfg.MoveTimeoutMs);
                    break;
                case StepKind.LinearMove:
                    _robot.MoveTo(step.Target, step.Motion, step.LinearSpeedMmS, step.BlendRadiusMm, _palletCfg.MoveTimeoutMs);
                    break;
                case StepKind.Magnet:
                    if (_palletCfg.MagnetIoEnabled)
                        _io.WriteOutput(_ioCfg.DoMagnet, step.MagnetOn);
                    else
                        _log.Info((step.MagnetOn ? "磁吸ON" : "磁吸OFF") +
                                  "：magnetIoEnabled=false，跳过 IO 写（纯空走）");
                    WaitInterruptible(step.WaitMs);
                    break;
                case StepKind.Wait:
                    WaitInterruptible(step.WaitMs);
                    break;
            }
        }

        private void WaitInterruptible(int ms)
        {
            var deadline = Environment.TickCount + ms;
            while (!_stopRequested && Environment.TickCount < deadline)
                Thread.Sleep(Math.Min(20, Math.Max(1, deadline - Environment.TickCount)));
        }
    }
}
