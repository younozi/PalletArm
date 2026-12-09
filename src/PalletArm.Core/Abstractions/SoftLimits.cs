namespace PalletArm.Core.Abstractions
{
    /// <summary>
    /// 控制器软限位（与 SDK ST_SOFT_LIMIT 对应的托管 DTO）。
    /// 关节软极限 6 轴（deg），空间软限位 6 分量 X/Y/Z/R/P/W（mm / deg）。
    /// Core 层不碰 SDK，换品牌只改 Mpsdk 的转换。
    /// </summary>
    public sealed class SoftLimits
    {
        /// <summary>关节软极限下限（deg，索引 0~5 = J1~J6）</summary>
        public double[] JntMin = new double[6];

        /// <summary>关节软极限上限（deg）</summary>
        public double[] JntMax = new double[6];

        /// <summary>空间软限位下限（X/Y/Z mm，R/P/W deg）</summary>
        public double[] SpaceMin = new double[6];

        /// <summary>空间软限位上限</summary>
        public double[] SpaceMax = new double[6];

        public SoftLimits Clone()
        {
            var c = (SoftLimits)MemberwiseClone();
            c.JntMin = (double[])JntMin.Clone();
            c.JntMax = (double[])JntMax.Clone();
            c.SpaceMin = (double[])SpaceMin.Clone();
            c.SpaceMax = (double[])SpaceMax.Clone();
            return c;
        }
    }
}
