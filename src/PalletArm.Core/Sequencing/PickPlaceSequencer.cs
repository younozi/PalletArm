using System.Collections.Generic;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;

namespace PalletArm.Core.Sequencing
{
    /// <summary>
    /// 取放动作编排（纯函数，无 SDK、无 IO 依赖，可单测）。
    /// 每件必须走完整八段，不允许"从高空直接松手"：
    ///   ① 到取料点上方 approachUp（默认 +150mm）        MOVJ
    ///   ② 垂直下降到取料点 z                             MOVL 速度 placeSpeed（默认 30mm/s），blend=0
    ///   ③ 磁吸 ON，等 magnetOnDelay（默认 300ms）
    ///   ④ 垂直上升到 approachUp
    ///   ⑤ 到放料点上方 approachUp                        MOVJ（带 blend）
    ///   ⑥ 垂直下降到落点 z                               MOVL 速度 placeSpeed，blend=0
    ///   ⑦ 磁吸 OFF（或 P3 起改走 IO 路径触发），等 magnetOffDelay
    ///   ⑧ 垂直上升 approachUp
    /// </summary>
    public sealed class PickPlaceSequencer
    {
        private readonly PalletConfig _pallet;
        private readonly IoConfig _io;

        public PickPlaceSequencer(PalletConfig pallet, IoConfig io)
        {
            _pallet = pallet;
            _io = io;
        }

        /// <summary>生成单件完整取放序列。pick/place 均为吸盘接触面位姿（含 toolOffsetZ）。</summary>
        public IReadOnlyList<MotionStep> BuildPickPlace(Pose pick, Pose place)
        {
            var up = _pallet.ApproachUpMm;
            var steps = new List<MotionStep>(8);

            // ---- 取料四段 ----
            steps.Add(new MotionStep
            {
                Kind = StepKind.Move,
                Name = "①取料点上方",
                Target = pick.WithZOffset(up),
                Motion = RobotMotionType.Joint,
                BlendRadiusMm = _pallet.ApproachBlendRadiusMm
            });
            steps.Add(new MotionStep
            {
                Kind = StepKind.LinearMove,
                Name = "②垂直下降到取料点",
                Target = pick,
                Motion = RobotMotionType.Linear,
                LinearSpeedMmS = _pallet.PlaceSpeedMmS,
                BlendRadiusMm = 0
            });
            steps.Add(new MotionStep
            {
                Kind = StepKind.Magnet,
                Name = "③磁吸ON",
                MagnetOn = true,
                WaitMs = _pallet.MagnetOnDelayMs
            });
            steps.Add(new MotionStep
            {
                Kind = StepKind.LinearMove,
                Name = "④取料后上升",
                Target = pick.WithZOffset(up),
                Motion = RobotMotionType.Linear,
                LinearSpeedMmS = _pallet.PlaceSpeedMmS,
                BlendRadiusMm = 0
            });

            // ---- 放料四段 ----
            steps.Add(new MotionStep
            {
                Kind = StepKind.Move,
                Name = "⑤放料点上方",
                Target = place.WithZOffset(up),
                Motion = RobotMotionType.Joint,
                BlendRadiusMm = _pallet.ApproachBlendRadiusMm
            });
            steps.Add(new MotionStep
            {
                Kind = StepKind.LinearMove,
                Name = "⑥垂直下降到落点",
                Target = place,
                Motion = RobotMotionType.Linear,
                LinearSpeedMmS = _pallet.PlaceSpeedMmS,
                BlendRadiusMm = 0
            });
            steps.Add(new MotionStep
            {
                Kind = StepKind.Magnet,
                Name = "⑦磁吸OFF",
                MagnetOn = false,
                WaitMs = _pallet.MagnetOffDelayMs
            });
            steps.Add(new MotionStep
            {
                Kind = StepKind.LinearMove,
                Name = "⑧放料后上升",
                Target = place.WithZOffset(up),
                Motion = RobotMotionType.Linear,
                LinearSpeedMmS = _pallet.PlaceSpeedMmS,
                BlendRadiusMm = 0
            });

            return steps;
        }
    }
}
