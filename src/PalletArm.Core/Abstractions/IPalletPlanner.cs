namespace PalletArm.Core.Abstractions
{
    using PalletArm.Core.Geometry;
    using PalletArm.Core.Models;

    /// <summary>垛盘当前布局（占地格占用情况），供算法模块查询垛顶高度</summary>
    public sealed class PalletLayout
    {
        /// <summary>垛盘原点位姿（基坐标 mm/deg）</summary>
        public Pose BasePose = new Pose();

        /// <summary>格子边长 mm（剧本 cellMm）</summary>
        public double CellMm = 100;

        /// <summary>已摆放的件（用于计算某占地格当前垛顶）</summary>
        public System.Collections.Generic.List<Models.PalletItem> PlacedItems =
            new System.Collections.Generic.List<Models.PalletItem>();

        /// <summary>
        /// 计算某个占地格 (gx, gy) 的当前垛顶高度（格单位，非 mm）。
        /// 语义提醒（剧本协议 §8）：z1 是箱子底面所在层；物理沉降由现场配置/算法侧保证，
        /// 这里只做静态几何统计。TODO 待与 GOPT 算法侧联调确认是否需要沉降修正。
        /// </summary>
        public int ComputeTopAt(int gx, int gy)
        {
            int top = 0;
            foreach (var it in PlacedItems)
            {
                double ox = (it.Rot == 1) ? it.W : it.L;
                double oy = (it.Rot == 1) ? it.L : it.W;
                bool overlap = gx >= it.X1 && gx < it.X1 + ox && gy >= it.Y1 && gy < it.Y1 + oy;
                if (overlap && it.Z1 + it.H > top) top = (int)(it.Z1 + it.H);
            }
            return top;
        }
    }

    /// <summary>一次码垛规划结果：摆放位姿 + 对应剧本件</summary>
    public sealed class PalletPlan
    {
        public Pose PlacePose = new Pose();
        public Models.PalletItem Item;
    }

    /// <summary>
    /// 码垛算法接入点。算法是外部黑盒（GOPT 三维装箱，输出 JSON 剧本），
    /// 本接口只保留「布局 + 新箱 → 摆放位姿」的最小协议；默认实现读取剧本、不做在线规划。
    /// </summary>
    public interface IPalletPlanner
    {
        /// <summary>输入当前垛状态 + 新箱尺寸，输出摆放位姿。</summary>
        PalletPlan Plan(PalletLayout layout, BoxSpec box, PalletPlan previous);
    }
}
