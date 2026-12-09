using System;
using System.Threading;
using PalletArm.Core.Geometry;

namespace PalletArm.Core.Abstractions
{
    /// <summary>运动类型：Joint = MOVJ（关节插补），Linear = MOVL（直线插补）</summary>
    public enum RobotMotionType
    {
        Joint,
        Linear
    }

    /// <summary>
    /// 机器人状态快照。单位约定：位置 mm、角度 deg（与 SDK 一致，Core 层不做任何单位换算）。
    /// 姿态约定：ZYX 欧拉角（先绕 Z(yaw)、再 Y(pitch)、再 X(roll)），与 ST_EULER/ST_HAR_EULER 一致。
    /// </summary>
    public sealed class RobotState
    {
        /// <summary>关节角（度），长度为控制器轴数</summary>
        public double[] JointDeg = new double[0];

        /// <summary>基坐标下的笛卡尔位姿（mm / deg）</summary>
        public Geometry.Pose CurrentPose = new Geometry.Pose();

        /// <summary>伺服使能（E_MP_MOTOR_STATUS_ENABLE）</summary>
        public bool ServoOn;

        /// <summary>运动中（E_MP_MOV_STATUS_IN_ACTION / IN_STOP_PROCESS）</summary>
        public bool Moving;

        /// <summary>急停已触发（E_MP_EMERGENCY_ACTIVE）</summary>
        public bool EmergencyStop;

        /// <summary>当前报警主码（0 = 无报警）</summary>
        public int AlarmCode;

        /// <summary>当前报警文本（SDK 中文释义）</summary>
        public string AlarmText = "";

        /// <summary>当前动作执行百分比（SDK 注释：停止后可能为 0.0 / 100.0 / -1.0）</summary>
        public double MotionPercent;

        /// <summary>状态更新时间（本机时间，来自订阅回调）</summary>
        public DateTime UpdateTime = DateTime.MinValue;

        public RobotState Clone()
        {
            var s = (RobotState)MemberwiseClone();
            s.JointDeg = (double[])JointDeg.Clone();
            s.CurrentPose = CurrentPose.Clone();
            return s;
        }
    }

    /// <summary>
    /// 机器人控制器抽象。实现方：PalletArm.Mpsdk.MpsdkRobotController（真机）、测试用 Fake。
    /// 所有阻塞式运动的超时语义见 SDK_NOTES.md §6。
    /// </summary>
    public interface IRobotController : IDisposable
    {
        bool IsConnected { get; }

        /// <summary>最新状态快照（由订阅回调线程持续更新，读侧线程安全）</summary>
        RobotState State { get; }

        /// <summary>状态变化事件（回调线程触发，订阅方自行切换线程）</summary>
        event EventHandler<RobotState> StateChanged;

        void Connect();
        void Disconnect();

        void EnableServo();     // 上电（前置：已取得控制权 + 示教员及以上）
        void DisableServo();    // 下电
        void ResetAlarms();     // 消警（MP_EliminateAllAlarm）
        void Stop();            // 立即停：预设运动走 MP_StopPlanTrajectory（急停按钮）

        /// <summary>全局速度百分比 1..100（MP_SetRobotSpeed）</summary>
        void SetSpeedPercent(int percent);

        /// <summary>
        /// 阻塞式单段运动：内部完成「下发 → 等运动中(IN_ACTION) → 等已停止(ALREADY_STOP)」，带超时。
        /// 下发 2s 内未见 IN_ACTION 时按 SDK_NOTES.md §6 复核到位情况，防误判。
        /// </summary>
        void MoveTo(Pose target, RobotMotionType type,
                    double linearSpeedMmS = 0, int blendRadiusMm = 0,
                    int timeoutMs = 30000);

        /// <summary>阻塞式关节运动（MOVJ）</summary>
        void MoveJoints(double[] jointsDeg, int timeoutMs = 30000);

        // ---- 非阻塞排队（码垛连续轨迹，实时运动模式）----
        void EnqueueLinear(Pose target, double linearSpeedMmS, int blendRadiusMm);
        void EnqueueJoint(double[] jointsDeg, int blendRadiusMm);
        void StartQueuedMotion();
        void ClearQueue();

        void SetTool(int toolId);
        void SetBase(int userFrameId);   // 用户坐标系（工件坐标系）

        /// <summary>读取控制器软限位（关节软极限 + 空间软限位）。前置：已连接。</summary>
        SoftLimits GetSoftLimits();

        /// <summary>
        /// 写入控制器软限位并回读校验（不一致抛异常）。前置：已取得控制权 + 机器人非运动状态。
        /// </summary>
        void SetSoftLimits(SoftLimits limits);
    }
}
