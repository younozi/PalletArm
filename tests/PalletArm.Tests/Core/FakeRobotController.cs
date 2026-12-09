using System;
using System.Collections.Generic;
using System.Threading;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Geometry;
using PalletArm.Tests.Core;

namespace PalletArm.Tests
{
    /// <summary>
    /// 假机器人控制器：完整 IRobotController 实现，不碰 SDK。
    /// 模拟真实时序：下发后 ~120ms 进入 Moving，再经 60~160ms 完成（模拟到位判定两阶段）。
    /// 记录全部运动与速度设置，供测试回放断言。
    /// </summary>
    public sealed class FakeRobotController : IRobotController
    {
        private readonly object _lock = new object();
        private readonly RobotState _state = new RobotState();
        private readonly List<string> _actions = new List<string>();
        private readonly List<Pose> _moves = new List<Pose>();
        private readonly List<double[]> _jointMoves = new List<double[]>();

        public int MoveCount => _moves.Count;
        public int JointMoveCount => _jointMoves.Count;
        public int MagnetPulseCount { get; private set; }
        public IReadOnlyList<Pose> Moves { get { lock (_lock) return _moves.ToArray(); } }
        public IReadOnlyList<string> Actions { get { lock (_lock) return _actions.ToArray(); } }
        public int LastSpeedPercent { get; private set; }

        public bool IsConnected { get; private set; }

        public RobotState State
        {
            get { lock (_lock) return _state.Clone(); }
        }

        public event EventHandler<RobotState> StateChanged;

        public void Connect()
        {
            IsConnected = true;
            lock (_lock) _actions.Add("CONNECT");
        }

        public void Disconnect()
        {
            IsConnected = false;
            lock (_lock) _actions.Add("DISCONNECT");
        }

        public void EnableServo() { lock (_lock) _actions.Add("SERVO_ON"); }
        public void DisableServo() { lock (_lock) _actions.Add("SERVO_OFF"); }
        public void ResetAlarms() { lock (_lock) _actions.Add("RESET_ALARMS"); }

        public void Stop()
        {
            lock (_lock) { _state.Moving = false; _actions.Add("STOP"); }
        }

        public void SetSpeedPercent(int percent)
        {
            LastSpeedPercent = percent;
            lock (_lock) _actions.Add("SPEED " + percent + "%");
        }

        public void MoveTo(Pose target, RobotMotionType type, double linearSpeedMmS = 0,
                           int blendRadiusMm = 0, int timeoutMs = 30000)
        {
            if (!IsConnected) throw new InvalidOperationException("未连接");
            if (target == null) throw new ArgumentNullException(nameof(target));
            lock (_lock)
            {
                _actions.Add(string.Format("MOVE {0} v={1:F0} blend={2} -> {3}", type, linearSpeedMmS, blendRadiusMm, target));
                _moves.Add(target.Clone());
            }
            SimulateMotion();
        }

        public void MoveJoints(double[] jointsDeg, int timeoutMs = 30000)
        {
            if (!IsConnected) throw new InvalidOperationException("未连接");
            lock (_lock)
            {
                _actions.Add("MOVE_JNT [" + string.Join(",", jointsDeg) + "]");
                _jointMoves.Add((double[])jointsDeg.Clone());
            }
            SimulateMotion();
        }

        public void EnqueueLinear(Pose target, double linearSpeedMmS, int blendRadiusMm)
        {
            lock (_lock) _actions.Add(string.Format("QUEUE_L v={0:F0} blend={1} -> {2}", linearSpeedMmS, blendRadiusMm, target));
        }

        public void EnqueueJoint(double[] jointsDeg, int blendRadiusMm)
        {
            lock (_lock) _actions.Add("QUEUE_JNT blend=" + blendRadiusMm);
        }

        public void StartQueuedMotion() { lock (_lock) _actions.Add("QUEUE_START"); }
        public void ClearQueue() { lock (_lock) _actions.Add("QUEUE_CLEAR"); }
        public void SetTool(int toolId) { lock (_lock) _actions.Add("TOOL " + toolId); }
        public void SetBase(int userFrameId) { if (userFrameId >= 0) lock (_lock) _actions.Add("BASE " + userFrameId); }

        private SoftLimits _softLimits = new SoftLimits();

        public SoftLimits GetSoftLimits() { lock (_lock) return _softLimits.Clone(); }

        public void SetSoftLimits(SoftLimits limits)
        {
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            lock (_lock) { _softLimits = limits.Clone(); _actions.Add("SET_SOFT_LIMITS"); }
        }

        /// <summary>模拟运动时序：启动窗口 ~120ms（> 可容错的订阅周期模拟），运动 ~80ms</summary>
        private void SimulateMotion()
        {
            Thread.Sleep(120);
            lock (_lock) { _state.Moving = true; MotionPercent = 50; }
            StateChanged?.Invoke(this, State);
            Thread.Sleep(80);
            lock (_lock) { _state.Moving = false; MotionPercent = 100; }
            StateChanged?.Invoke(this, State);
        }

        public double MotionPercent { get; private set; }

        public void Dispose()
        {
            IsConnected = false;
            lock (_lock) _actions.Add("DISPOSE");
        }
    }
}
