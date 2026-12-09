using System;
using System.Collections.Generic;
using System.Threading;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Logging;
using PalletArm.Core.Models;

namespace PalletArm.Core.Sequencing
{
    /// <summary>任务运行状态</summary>
    public enum TaskRunState { Idle, Running, Paused, Stopped, Finished, Failed }

    /// <summary>进度事件参数</summary>
    public sealed class TaskProgressEventArgs : EventArgs
    {
        public int Done;                 // 已完成件数
        public int Total;                // 总件数
        public PalletItem CurrentItem;   // 当前执行件
        public Pose PlacePose;           // 当前件目标位姿
        public string StepName = "";     // 当前八段步骤名
    }

    /// <summary>节拍统计</summary>
    public sealed class CycleStats
    {
        public int DoneCount;
        public double LastItemMs;
        public double AverageMs;
        public double MaxMs;
        public double EtaMs;    // 依据平均节拍估算
    }

    /// <summary>
    /// 码垛任务执行器：载入剧本 → 逐件「取—放」→ 实时进度与节拍。
    /// 运行在独立线程；UI 通过事件订阅（自行切线程）。暂停/停止响应粒度为单个步骤。
    /// </summary>
    public sealed class PalletTaskRunner
    {
        private readonly IRobotController _robot;
        private readonly IIoService _io;
        private readonly PalletConfig _palletCfg;
        private readonly IoConfig _ioCfg;
        private readonly ILog _log;
        private readonly PickPlaceSequencer _sequencer;

        private PalletScript _script;
        private Thread _thread;
        private volatile bool _stopRequested;
        private volatile bool _pauseRequested;
        private readonly ManualResetEventSlim _pauseGate = new ManualResetEventSlim(true); // true=放行

        public TaskRunState State { get; private set; } = TaskRunState.Idle;
        public CycleStats Stats { get; } = new CycleStats();
        public PalletScript Script => _script;

        public event EventHandler<TaskProgressEventArgs> Progress;
        public event EventHandler<TaskRunState> StateChanged;
        public event EventHandler<string> Finished;   // 结束消息（完成/停止/失败）

        public PalletTaskRunner(IRobotController robot, IIoService io,
                                PalletConfig palletCfg, IoConfig ioCfg, ILog log)
        {
            _robot = robot ?? throw new ArgumentNullException(nameof(robot));
            _io = io ?? throw new ArgumentNullException(nameof(io));
            _palletCfg = palletCfg ?? throw new ArgumentNullException(nameof(palletCfg));
            _ioCfg = ioCfg ?? throw new ArgumentNullException(nameof(ioCfg));
            _log = log ?? throw new ArgumentNullException(nameof(log));
            _sequencer = new PickPlaceSequencer(palletCfg, ioCfg);
        }

        /// <summary>载入剧本（可在 Idle 状态下随时更换）</summary>
        public void LoadScript(PalletScript script)
        {
            if (State == TaskRunState.Running || State == TaskRunState.Paused)
                throw new InvalidOperationException("任务运行中，不能换剧本");
            script.Validate();
            _script = script;
            ResetStats();
            _log.Info(string.Format("剧本已载入: {0}，共 {1} 件", script.Name, script.Items.Count));
        }

        public void Start()
        {
            if (_script == null) throw new InvalidOperationException("尚未载入剧本");
            if (State == TaskRunState.Running || State == TaskRunState.Paused) return;

            _stopRequested = false;
            _pauseRequested = false;
            _pauseGate.Set();
            ResetStats();
            SetState(TaskRunState.Running);

            _thread = new Thread(RunLoop) { IsBackground = true, Name = "PalletTaskRunner" };
            _thread.Start();
        }

        public void Pause()
        {
            if (State != TaskRunState.Running) return;
            _pauseRequested = true;
            _pauseGate.Reset();
            SetState(TaskRunState.Paused);
            _log.Info("任务已暂停");
        }

        public void Resume()
        {
            if (State != TaskRunState.Paused) return;
            _pauseRequested = false;
            _pauseGate.Set();
            SetState(TaskRunState.Running);
            _log.Info("任务已继续");
        }

        public void Stop()
        {
            if (State != TaskRunState.Running && State != TaskRunState.Paused) return;
            _stopRequested = true;
            _pauseGate.Set();          // 唤醒可能停在暂停门上的线程
            _robot.Stop();             // 立即停
            SetState(TaskRunState.Stopped);
        }

        // ---------------- 内部执行 ----------------

        private void ResetStats()
        {
            Stats.DoneCount = 0; Stats.LastItemMs = 0; Stats.AverageMs = 0; Stats.MaxMs = 0; Stats.EtaMs = 0;
        }

        private void SetState(TaskRunState s)
        {
            State = s;
            StateChanged?.Invoke(this, s);
        }

        /// <summary>垛盘原点位姿（配置 → Pose）</summary>
        private Pose BasePose()
        {
            var a = _palletCfg.BasePose;
            return new Pose(a[0], a[1], a[2], a[3], a[4], a[5]);
        }

        private void RunLoop()
        {
            var script = _script;
            var basePose = BasePose();
            var finishMsg = "任务完成";
            try
            {
                _robot.SetSpeedPercent(_palletCfg.TaskSpeedPercent);
                _log.Info(string.Format("任务开始: {0}，全局速度 {1}%", script.Name, _palletCfg.TaskSpeedPercent));

                var sw = System.Diagnostics.Stopwatch.StartNew();
                for (int i = 0; i < script.Items.Count; i++)
                {
                    if (_stopRequested) { finishMsg = "任务被停止"; break; }

                    var item = script.Items[i];
                    // 单件覆盖：item.pickPose / item.placePose（6 元素数组）优先，否则用全局配置/basePose 推算
                    var placePose = (item.PlacePose != null && item.PlacePose.Length == 6)
                        ? new Pose(item.PlacePose[0], item.PlacePose[1], item.PlacePose[2],
                                   item.PlacePose[3], item.PlacePose[4], item.PlacePose[5])
                        : PalletGrid.ItemToPlacePose(item, basePose, script.CellMm, _palletCfg.ToolOffsetZ);
                    var pickPose = (item.PickPose != null && item.PickPose.Length == 6)
                        ? new Pose(item.PickPose[0], item.PickPose[1], item.PickPose[2],
                                   item.PickPose[3], item.PickPose[4], item.PickPose[5])
                        : new Pose(
                            _palletCfg.PickPose[0], _palletCfg.PickPose[1], _palletCfg.PickPose[2],
                            _palletCfg.PickPose[3], _palletCfg.PickPose[4], _palletCfg.PickPose[5]);

                    var steps = _sequencer.BuildPickPlace(pickPose, placePose);

                    // 软件安全区校验：取料点/放料点及其上方接近点全部必须在盒内，超界拒绝执行
                    var up = _palletCfg.ApproachUpMm;
                    _palletCfg.SafeZone.EnsureInside(pickPose, "取料点(件" + item.Index + ")");
                    _palletCfg.SafeZone.EnsureInside(new Pose(pickPose.X, pickPose.Y, pickPose.Z + up, pickPose.Roll, pickPose.Pitch, pickPose.Yaw), "取料点上方(件" + item.Index + ")");
                    _palletCfg.SafeZone.EnsureInside(placePose, "放料点(件" + item.Index + ")");
                    _palletCfg.SafeZone.EnsureInside(new Pose(placePose.X, placePose.Y, placePose.Z + up, placePose.Roll, placePose.Pitch, placePose.Yaw), "放料点上方(件" + item.Index + ")");

                    sw.Restart();

                    for (int s = 0; s < steps.Count; s++)
                    {
                        if (_stopRequested) break;
                        _pauseGate.Wait();                       // 暂停门
                        if (_stopRequested) break;

                        OnProgress(i, script.Items.Count, item, placePose, steps[s].Name);
                        ExecuteStep(steps[s]);
                    }

                    if (_stopRequested) { finishMsg = "任务被停止"; break; }

                    // 节拍统计
                    sw.Stop();
                    Stats.DoneCount = i + 1;
                    Stats.LastItemMs = sw.Elapsed.TotalMilliseconds;
                    Stats.MaxMs = Math.Max(Stats.MaxMs, Stats.LastItemMs);
                    Stats.AverageMs = (Stats.AverageMs * i + Stats.LastItemMs) / (i + 1);
                    Stats.EtaMs = Stats.AverageMs * (script.Items.Count - (i + 1));
                    _log.Info(string.Format("件 {0}/{1} 完成，节拍 {2:F0}ms，平均 {3:F0}ms",
                        i + 1, script.Items.Count, Stats.LastItemMs, Stats.AverageMs));
                }

                // 全部件完成后的收尾停靠（如回原点），MOVJ 前往
                if (!_stopRequested && script.ParkPose != null && script.ParkPose.Length == 6)
                {
                    var park = new Pose(script.ParkPose[0], script.ParkPose[1], script.ParkPose[2],
                                        script.ParkPose[3], script.ParkPose[4], script.ParkPose[5]);
                    _palletCfg.SafeZone.EnsureInside(park, "收尾停靠点");
                    _log.Info("收尾：MOVJ 返回停靠点 " + park);
                    _robot.MoveTo(park, RobotMotionType.Joint, 0, 0, _palletCfg.MoveTimeoutMs);
                }
            }
            catch (Exception ex)
            {
                finishMsg = "任务失败: " + ex.Message;
                _log.Error(LogRedact.Mask(_palletCfg.GetType().Name, finishMsg));
                SetState(TaskRunState.Failed);
                Finished?.Invoke(this, finishMsg);
                return;
            }

            SetState(_stopRequested ? TaskRunState.Stopped : TaskRunState.Finished);
            _log.Info(finishMsg + string.Format("，完成 {0}/{1}", Stats.DoneCount, _script.Items.Count));
            Finished?.Invoke(this, finishMsg);
        }

        /// <summary>执行单步骤。P3 启用 UsePathIoTrigger 后，⑦ 段改由路径百分比触发。</summary>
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
                    {
                        _io.WriteOutput(_ioCfg.DoMagnet, step.MagnetOn);
                    }
                    else
                    {
                        _log.Info((step.MagnetOn ? "磁吸ON" : "磁吸OFF") +
                                  "：magnetIoEnabled=false，跳过 IO 写（磁吸硬件未接，纯空走）");
                    }
                    WaitInterruptible(step.WaitMs);
                    break;
                case StepKind.Wait:
                    WaitInterruptible(step.WaitMs);
                    break;
            }
        }

        /// <summary>可被停止打断的等待</summary>
        private void WaitInterruptible(int ms)
        {
            var deadline = Environment.TickCount + ms;
            while (!_stopRequested && Environment.TickCount < deadline)
            {
                _pauseGate.Wait();
                Thread.Sleep(Math.Min(20, Math.Max(1, deadline - Environment.TickCount)));
            }
        }

        private void OnProgress(int done, int total, PalletItem item, Pose placePose, string stepName)
        {
            Progress?.Invoke(this, new TaskProgressEventArgs
            {
                Done = done,
                Total = total,
                CurrentItem = item,
                PlacePose = placePose,
                StepName = stepName
            });
        }
    }
}
