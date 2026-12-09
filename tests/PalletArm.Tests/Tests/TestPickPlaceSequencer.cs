using System.Collections.Generic;
using PalletArm.Tests.Core;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Sequencing;

namespace PalletArm.Tests
{
    /// <summary>八段取放编排测试</summary>
    public static class TestPickPlaceSequencer
    {
        public static void RunAll()
        {
            Build_Eight_Steps_With_Config_Values();
            Descend_Blend_Zero_Precision_Stop();
        }

        private static PickPlaceSequencer MakeSequencer()
        {
            var pallet = new PalletConfig
            {
                ApproachUpMm = 150,
                PlaceSpeedMmS = 30,
                ApproachBlendRadiusMm = 5,
                MagnetOnDelayMs = 300,
                MagnetOffDelayMs = 300
            };
            var io = new IoConfig { DoMagnet = "DO_Magnet" };
            return new PickPlaceSequencer(pallet, io);
        }

        private static void Build_Eight_Steps_With_Config_Values()
        {
            var seq = MakeSequencer();
            var pick = new Pose(400, 300, 100, 180, 0, 0);
            var place = new Pose(1200, 1250, 1020, 180, 0, 90);
            var steps = seq.BuildPickPlace(pick, place);

            Assert.Equal(8, steps.Count, "每件必须完整八段");

            // ① approach MOVJ：z = 100+150
            Assert.Equal(StepKind.Move, steps[0].Kind, "①是 MOVJ");
            Assert.Near(250, steps[0].Target.Z, "① approach Z = pick.Z + 150");
            Assert.Equal(RobotMotionType.Joint, steps[0].Motion, "① 关节插补");
            Assert.Equal(5, steps[0].BlendRadiusMm, "① blend 来自配置");

            // ② 下降 MOVL：速度 30，blend=0
            Assert.Equal(StepKind.LinearMove, steps[1].Kind, "②是 MOVL");
            Assert.Near(100, steps[1].Target.Z, "② Z = pick.Z");
            Assert.Near(30, steps[1].LinearSpeedMmS, "② 下降速度 30mm/s");
            Assert.Equal(0, steps[1].BlendRadiusMm, "② blend=0 精确停");

            // ③ 磁吸 ON + 300ms
            Assert.Equal(StepKind.Magnet, steps[2].Kind, "③磁吸");
            Assert.True(steps[2].MagnetOn, "③ ON");
            Assert.Equal(300, steps[2].WaitMs, "③ 延时 300");

            // ⑤ approach 与 ⑥ 落点
            Assert.Equal(StepKind.Move, steps[4].Kind, "⑤是 MOVJ");
            Assert.Near(1170, steps[4].Target.Z, "⑤ approach Z = place.Z + 150");
            Assert.Equal(StepKind.LinearMove, steps[5].Kind, "⑥是 MOVL");
            Assert.Near(1020, steps[5].Target.Z, "⑥ Z = place.Z");

            // ⑦ 磁吸 OFF
            Assert.Equal(StepKind.Magnet, steps[6].Kind, "⑦磁吸");
            Assert.False(steps[6].MagnetOn, "⑦ OFF");
            Assert.Equal(300, steps[6].WaitMs, "⑦ 延时 300");

            // ⑧ 上升
            Assert.Equal(StepKind.LinearMove, steps[7].Kind, "⑧是 MOVL");
            Assert.Near(1170, steps[7].Target.Z, "⑧ 上升回 approach");
        }

        private static void Descend_Blend_Zero_Precision_Stop()
        {
            // 垂直下降必须 blend=0（精确对位，防止碰撞）——回归保护
            var seq = MakeSequencer();
            var steps = seq.BuildPickPlace(new Pose(0, 0, 100, 180, 0, 0), new Pose(100, 100, 100, 180, 0, 0));
            Assert.Equal(0, steps[1].BlendRadiusMm, "② blend=0");
            Assert.Equal(0, steps[5].BlendRadiusMm, "⑥ blend=0");
        }
    }
}
