using PalletArm.Core.Abstractions;
using PalletArm.Core.Geometry;

namespace PalletArm.Core.Sequencing
{
    /// <summary>取放八段编排中的步骤类型</summary>
    public enum StepKind
    {
        /// <summary>空移/过渡（MOVJ，带交融）</summary>
        Move,

        /// <summary>垂直下降/上升（MOVL，精确停）</summary>
        LinearMove,

        /// <summary>磁吸 IO 置位/复位 + 延时</summary>
        Magnet,

        /// <summary>纯等待</summary>
        Wait
    }

    /// <summary>单个动作步骤。速度/延时/安全高度全部来自配置，不写死。</summary>
    public sealed class MotionStep
    {
        public StepKind Kind;
        public string Name = "";

        /// <summary>运动目标位姿（Kind = Move / LinearMove 时有效）</summary>
        public Pose Target;

        /// <summary>运动插补类型</summary>
        public RobotMotionType Motion = RobotMotionType.Linear;

        /// <summary>直线速度 mm/s（0 = 用工程设置）</summary>
        public double LinearSpeedMmS;

        /// <summary>交融半径（SDK 注释 0-10，0 = 精确停）</summary>
        public int BlendRadiusMm;

        /// <summary>磁吸目标电平（Kind = Magnet 时有效）</summary>
        public bool MagnetOn;

        /// <summary>磁吸动作后的稳定等待 ms</summary>
        public int WaitMs;

        public string Describe()
        {
            switch (Kind)
            {
                case StepKind.Move:
                case StepKind.LinearMove:
                    return string.Format("{0}: {1} -> {2}, v={3:F0}mm/s, blend={4}", Name, Motion, Target, LinearSpeedMmS, BlendRadiusMm);
                case StepKind.Magnet:
                    return string.Format("{0}: 磁吸{1}, 等 {2}ms", Name, MagnetOn ? "ON" : "OFF", WaitMs);
                default:
                    return string.Format("{0}: 等待 {1}ms", Name, WaitMs);
            }
        }
    }
}
