using PalletArm.Core.Models;

namespace PalletArm.Core.Geometry
{
    /// <summary>
    /// GOPT 装箱剧本（格子坐标）→ 机器人位姿换算。
    /// 剧本语义（必须遵守，来源：码垛算法接入协议）：
    ///   1) z1 是箱子【底面】所在层，不是中心；
    ///   2) rot = 0/1，1 表示绕竖直轴（世界 Z）转 90°；l/w 始终是箱子【未旋转】的原始长宽；
    ///   3) 落座层高由「该占地格当前垛顶」决定（算法保证不悬空，物理沉降需现场标定 toolOffsetZ 吸收）。
    /// 单位：cellMm（格距 mm）、位姿 mm/deg。
    /// </summary>
    public static class PalletGrid
    {
        /// <summary>旋转后占地尺寸（格数）</summary>
        public static void Footprint(PalletItem item, out double ox, out double oy)
        {
            // 占格尺寸：rot=1 时 l/w 互换
            ox = (item.Rot == 1) ? item.W : item.L;
            oy = (item.Rot == 1) ? item.L : item.W;
        }

        /// <summary>
        /// 单件 → 放料位姿（吸盘接触面）。
        ///   X = base.X + (x1 + ox/2) * cellMm
        ///   Y = base.Y + (y1 + oy/2) * cellMm
        ///   Z = base.Z + (z1 + h)   * cellMm + toolOffsetZ   // toolOffsetZ = 磁吸盘厚度
        ///   Roll = 180（磁吸朝下）；Yaw = base.Yaw + 90 * rot
        /// </summary>
        public static Pose ItemToPlacePose(PalletItem item, Pose basePose, double cellMm, double toolOffsetZ)
        {
            double ox, oy;
            Footprint(item, out ox, out oy);

            double x = basePose.X + (item.X1 + ox / 2.0) * cellMm;
            double y = basePose.Y + (item.Y1 + oy / 2.0) * cellMm;
            double z = basePose.Z + (item.Z1 + item.H) * cellMm + toolOffsetZ;
            double roll = 180.0;
            double yaw = basePose.Yaw + 90.0 * item.Rot;
            return new Pose(x, y, z, roll, basePose.Pitch, yaw);
        }
    }
}
