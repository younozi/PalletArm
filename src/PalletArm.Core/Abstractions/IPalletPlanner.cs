using System.Collections.Generic;

namespace PalletArm.Core.Abstractions
{
    using PalletArm.Core.Geometry;
    using PalletArm.Core.Models;

    /// <summary>垛盘当前布局（占地格占用情况），供算法模块查询垛顶高度与已摆件</summary>
    public sealed class PalletLayout
    {
        /// <summary>垛盘原点位姿（基坐标 mm/deg）</summary>
        public Pose BasePose = new Pose();

        /// <summary>垛盘/容器格数尺寸（L, W, H）</summary>
        public PalletContainer Container = new PalletContainer { L = 10, W = 10, H = 10 };

        /// <summary>格子边长 mm（剧本 cellMm）</summary>
        public double CellMm = 100;

        /// <summary>磁吸盘厚度 mm（用于 ItemToPlacePose 换算 Z）</summary>
        public double ToolOffsetZ = 20.0;

        /// <summary>已摆放的件（用于计算某占地格当前垛顶，以及在线规划同步状态）</summary>
        public List<PalletItem> PlacedItems = new List<PalletItem>();

        /// <summary>
        /// 计算某个占地格 (gx, gy) 的当前垛顶高度（格单位，非 mm）。
        /// 语义提醒（剧本协议 §8）：z1 是箱子底面所在层；物理沉降由现场配置/算法侧保证，
        /// 这里只做静态几何统计。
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

        /// <summary>当前最高层（格数）</summary>
        public int ComputeMaxHeight()
        {
            int maxH = 0;
            foreach (var it in PlacedItems)
            {
                int top = (int)(it.Z1 + it.H);
                if (top > maxH) maxH = top;
            }
            return maxH;
        }

        /// <summary>当前空间利用率（已摆总体积 / 容器体积）</summary>
        public double ComputeVolumeRatio()
        {
            if (Container == null) return 0.0;
            double total = Container.L * Container.W * Container.H;
            if (total <= 0) return 0.0;
            double used = 0.0;
            foreach (var it in PlacedItems)
                used += it.L * it.W * it.H;
            return used / total;
        }
    }

    /// <summary>一次码垛规划结果：摆放位姿 + 对应剧本件 + 状态信息</summary>
    public sealed class PalletPlan
    {
        public bool Placed = true;
        public string Reason = "";
        public Pose PlacePose = new Pose();
        public PalletItem Item;
        public double VolumeRatio;
        public int MaxHeight;
        public double ElapsedMs;
    }

    /// <summary>模式 A（离线批量规划）输入请求</summary>
    public sealed class BatchPlanRequest
    {
        public string Name = "gopt_plan";
        public PalletContainer Container = new PalletContainer { L = 10, W = 10, H = 10 };
        public double CellMm = 100.0;

        /// <summary>箱子尺寸列表；若为空且 GenerateCount > 0，则由 GOPT 生成测试箱单</summary>
        public List<BoxSpec> Boxes = new List<BoxSpec>();

        /// <summary>Boxes 的单位："mm" 或 "grid"（默认 "mm"，与 BoxSpec 一致）</summary>
        public string Units = "mm";

        /// <summary>自动生成模式（当 Boxes 为空时生效）："random" 或 "cut"</summary>
        public string GenerateMode = "random";
        public int GenerateCount = 0;
        public int Seed = 5;

        public bool? Deterministic;
        public bool? EnableRotation;
        public bool? StopOnFull;
    }

    /// <summary>模式 A 拒绝（无法放入）的单件信息</summary>
    public sealed class RejectedBoxInfo
    {
        public int SourceIndex;
        public double L, W, H;
        public string Reason = "";
    }

    /// <summary>模式 A（离线批量规划）输出结果</summary>
    public sealed class BatchPlanResult
    {
        public PalletScript Script;
        public int RequestedCount;
        public int PlacedCount;
        public int RejectedCount;
        public double VolumeRatio;
        public int MaxHeight;
        public double ElapsedMs;
        public List<RejectedBoxInfo> RejectedItems = new List<RejectedBoxInfo>();
    }

    /// <summary>
    /// 码垛算法接入点（模式 B：在线逐件规划）。
    /// 输入当前垛状态 + 新箱尺寸，实时输出摆放位姿与对应 PalletItem。
    /// </summary>
    public interface IPalletPlanner
    {
        /// <summary>输入当前垛状态 + 新箱尺寸（mm），输出摆放位姿与件信息（若无法摆放 Placed=false）。</summary>
        PalletPlan Plan(PalletLayout layout, BoxSpec box, PalletPlan previous);
    }

    /// <summary>
    /// 码垛算法批量规划扩展接口（模式 A：输入箱单直接生成标准 PalletScript）。
    /// </summary>
    public interface IBatchPalletPlanner : IPalletPlanner
    {
        BatchPlanResult PlanBatch(BatchPlanRequest request);
    }
}
