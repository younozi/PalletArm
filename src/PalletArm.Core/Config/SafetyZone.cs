using PalletArm.Core.Geometry;

namespace PalletArm.Core.Config
{
    /// <summary>
    /// 软件安全区（防撞框架/墙）：所有程序下发的目标位姿都必须落在盒内，超界直接拒绝执行。
    /// 注意：只拦截「程序目标点」，MOVJ 关节插补的路径中间过程不可控，不能替代控制器侧软限位与物理防护。
    /// 现场按框架内壁实际尺寸修改 config/pallet.json 的 safeZone。
    /// </summary>
    public sealed class SafetyZone
    {
        public double XMin = 100.0;
        public double XMax = 850.0;
        public double YMin = -400.0;
        public double YMax = 400.0;
        public double ZMin = 30.0;
        public double ZMax = 900.0;

        /// <summary>校验位姿，超界返回描述文字，安全返回 null。</summary>
        public string Check(Pose p)
        {
            if (p == null) return "位姿为空";
            if (p.X < XMin || p.X > XMax) return string.Format("X={0:F1} 超出 [{1:F0}, {2:F0}]", p.X, XMin, XMax);
            if (p.Y < YMin || p.Y > YMax) return string.Format("Y={0:F1} 超出 [{1:F0}, {2:F0}]", p.Y, YMin, YMax);
            if (p.Z < ZMin || p.Z > ZMax) return string.Format("Z={0:F1} 超出 [{1:F0}, {2:F0}]", p.Z, ZMin, ZMax);
            return null;
        }

        /// <summary>校验失败直接抛异常（带点位标签），阻止下发。</summary>
        public void EnsureInside(Pose p, string label)
        {
            string bad = Check(p);
            if (bad != null)
                throw new System.InvalidOperationException(
                    "【安全区拦截】" + label + " 目标点超界: " + bad +
                    "。请在 config/pallet.json 的 safeZone 中核对限位范围，或确认该点位是否真的安全。");
        }
    }
}
