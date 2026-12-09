using PalletArm.Tests.Core;
using PalletArm.Core.Geometry;
using PalletArm.Core.Models;

namespace PalletArm.Tests
{
    /// <summary>
    /// PalletGrid 剧本→位姿换算测试。
    /// 参考值手工推算（公式见 PalletGrid 注释，与算法协议逐字对齐）：
    ///   剧本: {index:1, l:5, w:4, h:5, x1:0, y1:0, z1:0, rot:1}
    ///   cellMm=100, base=(1000, 0, 500, 0,0,0), toolOffsetZ=20
    ///   rot=1 → ox=w=4, oy=l=5
    ///   X = 1000 + (0 + 4/2)*100 = 1200
    ///   Y = 0    + (0 + 5/2)*100 = 250
    ///   Z = 500  + (0+5)*100 + 20 = 1020
    ///   Roll=180, Yaw=0+90*1=90
    /// </summary>
    public static class TestPalletGrid
    {
        public static void RunAll()
        {
            Item_Rot1_Reference();
            Item_Rot0_Reference();
            Item_SecondLayer();
            FootprintRules();
            ScriptValidate();
        }

        private static void Item_Rot1_Reference()
        {
            var item = new PalletItem { Index = 1, L = 5, W = 4, H = 5, X1 = 0, Y1 = 0, Z1 = 0, Rot = 1 };
            var basePose = new Pose(1000, 0, 500, 0, 0, 0);
            var p = PalletGrid.ItemToPlacePose(item, basePose, 100, 20);

            Assert.Near(1200, p.X, "rot=1 X");
            Assert.Near(250, p.Y, "rot=1 Y");
            Assert.Near(1020, p.Z, "rot=1 Z");
            Assert.Near(180, p.Roll, "rot=1 Roll");
            Assert.Near(90, p.Yaw, "rot=1 Yaw");
        }

        private static void Item_Rot0_Reference()
        {
            // l=5,w=4 rot=0：ox=5, oy=4；X=1000+250=1250, Y=0+200=200, Yaw=0
            var item = new PalletItem { Index = 2, L = 5, W = 4, H = 5, X1 = 0, Y1 = 0, Z1 = 0, Rot = 0 };
            var basePose = new Pose(1000, 0, 500, 0, 0, 0);
            var p = PalletGrid.ItemToPlacePose(item, basePose, 100, 20);

            Assert.Near(1250, p.X, "rot=0 X");
            Assert.Near(200, p.Y, "rot=0 Y");
            Assert.Near(1020, p.Z, "rot=0 Z");
            Assert.Near(180, p.Roll, "rot=0 Roll");
            Assert.Near(0, p.Yaw, "rot=0 Yaw");
        }

        private static void Item_SecondLayer()
        {
            // 第二层 (z1=5)：Z = 500 + (5+5)*100 + 20 = 1520
            var item = new PalletItem { Index = 3, L = 5, W = 4, H = 5, X1 = 2, Y1 = 3, Z1 = 5, Rot = 0 };
            var basePose = new Pose(1000, 0, 500, 0, 0, 0);
            var p = PalletGrid.ItemToPlacePose(item, basePose, 100, 20);

            Assert.Near(1520, p.Z, "第二层 Z");
            Assert.Near(1450, p.X, "第二层 X");   // 1000 + (2+2.5)*100
            Assert.Near(500, p.Y, "第二层 Y");    // 0 + (3+2)*100
        }

        private static void FootprintRules()
        {
            double ox, oy;
            var i0 = new PalletItem { L = 5, W = 4, Rot = 0 };
            PalletGrid.Footprint(i0, out ox, out oy);
            Assert.Near(5, ox, "rot=0 ox=l");
            Assert.Near(4, oy, "rot=0 oy=w");

            var i1 = new PalletItem { L = 5, W = 4, Rot = 1 };
            PalletGrid.Footprint(i1, out ox, out oy);
            Assert.Near(4, ox, "rot=1 ox=w");
            Assert.Near(5, oy, "rot=1 oy=l");
        }

        private static void ScriptValidate()
        {
            Assert.Throws<System.IO.InvalidDataException>(
                () => new PalletScript { CellMm = 0 }.Validate(), "cellMm=0 必须抛");
            Assert.Throws<System.IO.InvalidDataException>(
                () => new PalletScript { CellMm = 100, Items = new System.Collections.Generic.List<PalletItem>() }.Validate(),
                "空剧本必须抛");
            Assert.Throws<System.IO.InvalidDataException>(
                () => new PalletScript
                {
                    CellMm = 100,
                    Items = new System.Collections.Generic.List<PalletItem>
                    {
                        new PalletItem { Index = 1, L = 5, W = 4, H = 5, X1 = 0, Y1 = 0, Z1 = 0, Rot = 2 }
                    }
                }.Validate(), "rot=2 必须抛");
        }
    }
}
