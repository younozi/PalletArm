namespace PalletArm.Core.Config
{
    /// <summary>
    /// 码垛工艺配置（config/pallet.json）。所有速度、延时、安全高度都是配置项，不写死在代码里。
    /// </summary>
    public sealed class PalletConfig
    {
        /// <summary>垛盘原点位姿（基坐标 mm/deg，现场标定后写入）</summary>
        public double[] BasePose = { 800.0, 0.0, 100.0, 0.0, 0.0, 0.0 }; // X,Y,Z,Roll,Pitch,Yaw

        /// <summary>取料点位姿（基坐标，吸盘接触面）</summary>
        public double[] PickPose = { 400.0, 300.0, 100.0, 180.0, 0.0, 0.0 };

        /// <summary>提升安全高度 mm（approachUp，默认 +150）</summary>
        public double ApproachUpMm = 150.0;

        /// <summary>下降/对位直线速度 mm/s（默认 30）</summary>
        public double PlaceSpeedMmS = 30.0;

        /// <summary>过渡段（MOVJ approach）交融半径；SDK 注释 0-10，0=精确停</summary>
        public int ApproachBlendRadiusMm = 5;

        /// <summary>磁吸盘厚度 mm（toolOffsetZ，放料 Z = 垛顶 + 吸盘厚度）</summary>
        public double ToolOffsetZ = 20.0;

        /// <summary>工具号</summary>
        public int ToolId = 0;

        /// <summary>工件（用户坐标系）号，-1 = 不使用</summary>
        public int WorkPieceId = -1;

        /// <summary>磁吸 ON 延时 ms（默认 300）</summary>
        public int MagnetOnDelayMs = 300;

        /// <summary>磁吸 OFF 延时 ms</summary>
        public int MagnetOffDelayMs = 300;

        /// <summary>磁吸 IO 写开关：磁吸硬件未接时必须 false（Runner/按钮只打日志，不向控制器写 IO）。
        /// 现场教训：写占位 DO jiaju_state(Key=1104) 会触发控制器 IO 报警，随后运动被 0x82068019 拒绝。</summary>
        public bool MagnetIoEnabled = false;

        /// <summary>放料是否用「运动到百分比自动触发 IO」（P3 磁吸联调启用；P2 阶段用 WriteOutput+延时）</summary>
        public bool UsePathIoTrigger = false;

        /// <summary>路径百分比触发点（100 = 到点即触发）</summary>
        public double PathTriggerPercent = 100.0;

        /// <summary>回原点关节角（度，6 轴）</summary>
        public double[] HomeJoints = { 0, 0, 90, 0, 90, 0 };

        /// <summary>码垛阶段全局速度百分比</summary>
        public int TaskSpeedPercent = 50;

        /// <summary>单段运动到位超时 ms（取放各段共用）</summary>
        public int MoveTimeoutMs = 30000;

        /// <summary>软件安全区（防撞框架/墙）：程序下发的目标点全部校验，超界拒绝执行</summary>
        public SafetyZone SafeZone = new SafetyZone();

        /// <summary>J1 关节软极限 [min,max]（deg，「同步软限位」按钮写入控制器用；其余轴/空间 R/P/W 分量保持控制器现值）</summary>
        public double[] J1SoftLimitDeg = { -110.0, 10.0 };

        public void Validate()
        {
            if (BasePose == null || BasePose.Length != 6) throw new System.ArgumentException("pallet.json: basePose 必须 6 元素 [X,Y,Z,Roll,Pitch,Yaw]");
            if (PickPose == null || PickPose.Length != 6) throw new System.ArgumentException("pallet.json: pickPose 必须 6 元素");
            if (ApproachUpMm < 0 || PlaceSpeedMmS <= 0) throw new System.ArgumentException("pallet.json: approachUpMm >= 0 且 placeSpeedMmS > 0");
            if (ToolOffsetZ < 0) throw new System.ArgumentException("pallet.json: toolOffsetZ >= 0");
            if (MagnetOnDelayMs < 0 || MagnetOffDelayMs < 0) throw new System.ArgumentException("pallet.json: 磁吸延时 >= 0");
            if (TaskSpeedPercent < 1 || TaskSpeedPercent > 100) throw new System.ArgumentException("pallet.json: taskSpeedPercent 必须在 1..100");
            if (SafeZone == null || SafeZone.XMin >= SafeZone.XMax || SafeZone.YMin >= SafeZone.YMax || SafeZone.ZMin >= SafeZone.ZMax)
                throw new System.ArgumentException("pallet.json: safeZone 必须满足 Min < Max");
            if (J1SoftLimitDeg == null || J1SoftLimitDeg.Length != 2 || J1SoftLimitDeg[0] >= J1SoftLimitDeg[1])
                throw new System.ArgumentException("pallet.json: j1SoftLimitDeg 必须为 [min,max] 且 min < max");
        }
    }
}
