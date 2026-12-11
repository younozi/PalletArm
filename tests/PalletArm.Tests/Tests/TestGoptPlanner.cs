using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Models;
using PalletArm.Core.Planning;
using PalletArm.Core.Sequencing;
using PalletArm.Tests.Core;
using PalletArm.Vision;

namespace PalletArm.Tests
{
    /// <summary>
    /// GOPT 码垛算法接入集成测试（覆盖模式 A 批量规划 + 模式 B 在线逐件 + 视觉队列 + FakeRobot 回放）。
    /// </summary>
    public static class TestGoptPlanner
    {
        public static void RunAll()
        {
            ParseBoxList_Works();
            PlannerConfig_RelativePaths_Work();

            var repoRoot = FindRepoRoot();
            var plannerCfgPath = Path.Combine(repoRoot, "config", "planner.json");
            Assert.True(File.Exists(plannerCfgPath), "config/planner.json 必须存在: " + plannerCfgPath);

            var cfg = ConfigStore.Load<PlannerConfig>(plannerCfgPath);
            Assert.True(File.Exists(cfg.ResolveServiceScriptPath(repoRoot)), "gopt_planner_service.py 必须存在");

            var log = new TestLog();
            using (var planner = new GoptPalletPlanner(cfg, log, repoRoot))
            {
                Assert.True(planner.Ping(), "GOPT 推理服务 Ping 必须返回就绪");

                ModeA_BatchPlan_SaveReload_And_Replay(planner, log);
                ModeB_OnlinePlan_Vision_And_Unplaceable(planner, repoRoot, log);
            }
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 8 && dir != null; i++)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PalletArm.sln")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("找不到 PalletArm.sln 所在仓库根目录");
        }

        private static void PlannerConfig_RelativePaths_Work()
        {
            var tmpRoot = Path.Combine(Path.GetTempPath(), "palletarm_rel_test_" + Guid.NewGuid().ToString("N"));
            var appDir = Path.Combine(tmpRoot, "PalletArm.App");
            var goptDir = Path.Combine(tmpRoot, "GOPT-main");
            var modelsDir = Path.Combine(tmpRoot, "models");
            var pthFile = Path.Combine(modelsDir, "policy_step_best.pth");
            try
            {
                Directory.CreateDirectory(appDir);
                Directory.CreateDirectory(goptDir);
                Directory.CreateDirectory(modelsDir);
                File.WriteAllText(pthFile, "dummy");

                var cfg = new PlannerConfig
                {
                    PythonExe = "python",
                    GoptRepoDir = "..\\GOPT-main",
                    CheckpointPath = "..\\models\\policy_step_best.pth",
                    ServiceScriptPath = "scripts\\gopt_planner_service.py"
                };
                Assert.Equal("python", cfg.ResolvePythonExe(appDir), "裸命令 python 应原样保留供 PATH 查找");
                Assert.Equal(Path.GetFullPath(goptDir), cfg.ResolveGoptRepoDir(appDir), "相对 GoptRepoDir 应解析成功");
                Assert.Equal(Path.GetFullPath(pthFile), cfg.ResolveCheckpointPath(appDir), "相对 CheckpointPath 应解析成功");
            }
            finally
            {
                try { if (Directory.Exists(tmpRoot)) Directory.Delete(tmpRoot, true); } catch { }
            }
        }

        private static void ParseBoxList_Works()
        {
            var boxes = GoptPalletPlanner.ParseBoxListText(
                "# 注释行\n" +
                "4,3,3 @2\n" +
                "5 4 2\n" +
                "3*3*2\n");
            Assert.Equal(4, boxes.Count, "应解析出 4 个箱子（含 @2 展开）");
            Assert.Near(4, boxes[0].L, "第 1 件 L");
            Assert.Near(4, boxes[1].L, "第 2 件 L（展开）");
            Assert.Near(5, boxes[2].L, "第 3 件 L");
            Assert.Near(3, boxes[3].L, "第 4 件 L");
        }

        private static void ModeA_BatchPlan_SaveReload_And_Replay(GoptPalletPlanner planner, TestLog log)
        {
            var req = new BatchPlanRequest
            {
                Name = "test_gopt_modeA",
                Container = new PalletContainer { L = 10, W = 10, H = 10 },
                CellMm = 100.0,
                Units = "grid",
                Boxes = new List<BoxSpec>
                {
                    new BoxSpec { L = 4, W = 3, H = 3 },
                    new BoxSpec { L = 4, W = 3, H = 3 },
                    new BoxSpec { L = 3, W = 3, H = 2 },
                    new BoxSpec { L = 5, W = 4, H = 3 },
                    new BoxSpec { L = 3, W = 2, H = 2 },
                    new BoxSpec { L = 4, W = 4, H = 2 }
                }
            };

            var res = planner.PlanBatch(req);
            Assert.Equal(6, res.RequestedCount, "模式A 请求 6 件");
            Assert.Equal(6, res.PlacedCount, "模式A 6 件全部放入 10x10x10 垛盘");
            Assert.Equal(0, res.RejectedCount, "模式A 无拒绝件");
            Assert.True(res.VolumeRatio > 0.1, "模式A 空间利用率应 > 0.1");
            AssertNoOverlapAndInBounds(res.Script);

            // 验证保存与重新加载闭环
            var tmpPath = Path.Combine(Path.GetTempPath(), "palletarm_test_gopt_script.json");
            GoptPalletPlanner.SaveScriptToJson(res.Script, tmpPath);
            var reloaded = PalletScript.LoadFromJsonFile(tmpPath);
            File.Delete(tmpPath);
            Assert.Equal(res.Script.Items.Count, reloaded.Items.Count, "保存后重载件数一致");
            Assert.Equal(res.Script.Items[0].X1, reloaded.Items[0].X1, "保存后重载首件 X1 一致");

            // 交给 PalletTaskRunner + FakeRobot 全流程执行
            var robot = new FakeRobotController();
            var io = new FakeIoService();
            var palletCfg = MakeFastTestPalletConfig();
            var ioCfg = new IoConfig { DoMagnet = "DO_Magnet" };

            var runner = new PalletTaskRunner(robot, io, palletCfg, ioCfg, log);
            var done = new ManualResetEventSlim(false);
            TaskRunState finalState = TaskRunState.Idle;
            runner.Finished += (s, msg) => { finalState = runner.State; done.Set(); };

            robot.Connect();
            robot.EnableServo();
            runner.LoadScript(reloaded);
            runner.Start();

            Assert.True(done.Wait(TimeSpan.FromSeconds(30)), "模式A 6 件 FakeRobot 回放应在 30s 内完成");
            Assert.Equal(TaskRunState.Finished, finalState, "模式A 最终状态 Finished");
            Assert.Equal(6, runner.Stats.DoneCount, "模式A 完成 6/6");
            Assert.Equal(36, robot.MoveCount, "模式A 每件 6 次运动，共 36 次");
            Assert.Equal(6, io.MagnetOnCount, "模式A 磁吸 ON 6 次");
            Assert.Equal(6, io.MagnetOffCount, "模式A 磁吸 OFF 6 次");
            robot.Dispose();
        }

        private static void ModeB_OnlinePlan_Vision_And_Unplaceable(GoptPalletPlanner planner, string repoRoot, TestLog log)
        {
            var robot = new FakeRobotController();
            var io = new FakeIoService();
            var palletCfg = MakeFastTestPalletConfig();
            var ioCfg = new IoConfig { DoMagnet = "DO_Magnet" };

            robot.Connect();
            robot.EnableServo();

            var online = new OnlinePalletRunner(robot, io, planner, palletCfg, ioCfg, log,
                new PalletContainer { L = 10, W = 10, H = 10 }, 100.0);

            // 1) 仅试算落点（不提交 Layout，不驱动机器人）
            var dry = online.PlanNextOnly(new BoxSpec { L = 400, W = 300, H = 300 }, commitToLayout: false);
            Assert.True(dry.Placed, "在线试算应成功");
            Assert.Equal(0, online.Layout.PlacedItems.Count, "仅试算不应写入 Layout");
            Assert.Equal(0, robot.MoveCount, "仅试算不应触发机器人运动");

            // 2) 在线逐件真实执行 2 件
            var p1 = online.ExecuteOneBox(new BoxSpec { L = 400, W = 300, H = 300 });
            Assert.True(p1.Placed, "在线第 1 件应放置成功");
            Assert.Equal(1, online.Layout.PlacedItems.Count, "第 1 件后 Layout=1");
            Assert.Equal(6, robot.MoveCount, "第 1 件 6 次运动");

            var p2 = online.ExecuteOneBox(new BoxSpec { L = 500, W = 400, H = 200 });
            Assert.True(p2.Placed, "在线第 2 件应放置成功");
            Assert.Equal(2, online.Layout.PlacedItems.Count, "第 2 件后 Layout=2");
            Assert.Equal(12, robot.MoveCount, "第 2 件后共 12 次运动");

            // 3) 校验 ComputeTopAt 与 PlacePose 公式一致性
            int expectedTop = online.Layout.ComputeTopAt(p1.Item.X1, p1.Item.Y1);
            Assert.True(expectedTop >= p1.Item.Z1 + (int)p1.Item.H, "ComputeTopAt 应不低于第 1 件顶面");
            var recomputed = PalletGrid.ItemToPlacePose(p2.Item, online.Layout.BasePose, online.Layout.CellMm, online.Layout.ToolOffsetZ);
            Assert.Near(recomputed.X, p2.PlacePose.X, "在线 PlacePose.X 与 PalletGrid 一致");
            Assert.Near(recomputed.Y, p2.PlacePose.Y, "在线 PlacePose.Y 与 PalletGrid 一致");
            Assert.Near(recomputed.Z, p2.PlacePose.Z, "在线 PlacePose.Z 与 PalletGrid 一致");

            // 4) 视觉队列连续在线码垛（ManualVisionSource，3 件）
            var visionPath = Path.Combine(repoRoot, "config", "试跑_视觉队列_示例.json");
            Assert.True(File.Exists(visionPath), "示例视觉箱单必须存在: " + visionPath);
            var vision = new ManualVisionSource(visionPath);
            int visionPlaced = online.RunFromVisionAsync(vision, CancellationToken.None).GetAwaiter().GetResult();
            Assert.Equal(3, visionPlaced, "视觉队列 3 件应全部码放成功");
            Assert.Equal(5, online.Layout.PlacedItems.Count, "累计在线已码 5 件");
            Assert.Equal(30, robot.MoveCount, "5 件共 30 次运动");

            // 5) 超大无法放入的箱子：安全拒绝且不触发机器人运动
            var oversized = online.ExecuteOneBox(new BoxSpec { L = 1100, W = 1100, H = 1100 });
            Assert.True(!oversized.Placed, "超尺寸箱子必须返回 Placed=false");
            Assert.Equal(5, online.Layout.PlacedItems.Count, "拒绝件不得写入 Layout");
            Assert.Equal(30, robot.MoveCount, "拒绝件不得驱动机器人");

            robot.Dispose();
        }

        private static PalletConfig MakeFastTestPalletConfig()
        {
            var cfg = new PalletConfig
            {
                TaskSpeedPercent = 50,
                MagnetOnDelayMs = 5,
                MagnetOffDelayMs = 5,
                MagnetIoEnabled = true,
                SafeZone = new SafetyZone { XMin = -5000, XMax = 5000, YMin = -5000, YMax = 5000, ZMin = -5000, ZMax = 5000 }
            };
            return cfg;
        }

        private static void AssertNoOverlapAndInBounds(PalletScript script)
        {
            for (int i = 0; i < script.Items.Count; i++)
            {
                var a = script.Items[i];
                double ax, ay;
                PalletGrid.Footprint(a, out ax, out ay);
                Assert.True(a.X1 >= 0 && a.X1 + ax <= script.Container.L + 1e-6, "件 " + a.Index + " X 不越界");
                Assert.True(a.Y1 >= 0 && a.Y1 + ay <= script.Container.W + 1e-6, "件 " + a.Index + " Y 不越界");
                Assert.True(a.Z1 >= 0 && a.Z1 + a.H <= script.Container.H + 1e-6, "件 " + a.Index + " Z 不越界");

                for (int j = i + 1; j < script.Items.Count; j++)
                {
                    var b = script.Items[j];
                    double bx, by;
                    PalletGrid.Footprint(b, out bx, out by);
                    bool ox = a.X1 < b.X1 + bx && b.X1 < a.X1 + ax;
                    bool oy = a.Y1 < b.Y1 + by && b.Y1 < a.Y1 + ay;
                    bool oz = a.Z1 < b.Z1 + b.H && b.Z1 < a.Z1 + a.H;
                    Assert.True(!(ox && oy && oz), string.Format("件 {0} 与件 {1} 发生三维重叠", a.Index, b.Index));
                }
            }
        }
    }
}
