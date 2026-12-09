using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using PalletArm.Tests.Core;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Logging;
using PalletArm.Core.Models;
using PalletArm.Core.Sequencing;

namespace PalletArm.Tests
{
    /// <summary>
    /// FakeRobot 全流程剧本回放：33 件剧本 → PalletTaskRunner 完整跑完。
    /// 验收点（对应提示词 §10）：33/33 全部完成、每件 8 段动作、磁吸 ON/OFF 次数、全局速度生效、无异常。
    /// </summary>
    public static class TestScriptReplay
    {
        public static void RunAll()
        {
            Replay_33_Items_Full_Flow();
            Pause_And_Stop_Work();
        }

        private static PalletScript MakeScript(int count)
        {
            // 33 件 2 层交错摆放（模拟 GOPT 输出）
            var script = new PalletScript
            {
                Name = "fake_replay_" + count,
                Container = new PalletContainer { L = 10, W = 10, H = 10 },
                CellMm = 100
            };
            for (int i = 0; i < count; i++)
            {
                int idx = i % 50;
                script.Items.Add(new PalletItem
                {
                    Index = i + 1,
                    L = 5, W = 4, H = 5,
                    X1 = idx % 2 == 0 ? 0 : 5,
                    Y1 = (idx / 2) % 2 == 0 ? 0 : 5,
                    Z1 = i / 50 * 5,
                    Rot = idx % 2
                });
            }
            return script;
        }

        private static void Replay_33_Items_Full_Flow()
        {
            var robot = new FakeRobotController();
            var io = new FakeIoService();
            var log = new TestLog();
            var palletCfg = new PalletConfig { TaskSpeedPercent = 50, MagnetOnDelayMs = 5, MagnetOffDelayMs = 5, MagnetIoEnabled = true };
            palletCfg.SafeZone = new SafetyZone { XMin = -5000, XMax = 5000, YMin = -5000, YMax = 5000, ZMin = -5000, ZMax = 5000 };
            var ioCfg = new IoConfig { DoMagnet = "DO_Magnet" };

            var runner = new PalletTaskRunner(robot, io, palletCfg, ioCfg, log);
            {
                var done = new ManualResetEventSlim(false);
                TaskRunState finalState = TaskRunState.Idle;
                int progressCount = 0;
                runner.Progress += (s, e) => Interlocked.Increment(ref progressCount);
                runner.Finished += (s, msg) => { finalState = runner.State; done.Set(); };

                robot.Connect();
                robot.EnableServo();

                runner.LoadScript(MakeScript(33));
                runner.Start();
                Assert.True(done.Wait(TimeSpan.FromSeconds(120)), "33 件回放应在 120s 内完成（实际每件~200ms 模拟时延）");

                Assert.Equal(33, runner.Stats.DoneCount, "33/33 全部完成");
                Assert.Equal(TaskRunState.Finished, finalState, "最终状态 Finished");
                Assert.True(progressCount >= 33 * 8, "每件至少 8 次进度事件，实际 " + progressCount);
                Assert.Equal(33 * 6, robot.MoveCount, "每件 6 次 MoveTo（①⑤ MOVJ + ②④⑥⑧ MOVL）");
                Assert.Equal(33, io.MagnetOnCount, "磁吸 ON 33 次");
                Assert.Equal(33, io.MagnetOffCount, "磁吸 OFF 33 次");
                Assert.Equal(50, robot.LastSpeedPercent, "全局速度 50% 已下发");

                // 取放位置抽查：第 1 件 rot=0, ox=l=5, base=(800,0) → X=800+(0+5/2)*100=1050; Y=0+(0+4/2)*100=200
                var moves = robot.Moves;
                bool foundPlace = moves.Any(m => Math.Abs(m.X - 1050) < 1e-6 && Math.Abs(m.Y - 200) < 1e-6);
                Assert.True(foundPlace, "第 1 件放料位 (1050,200) 出现在运动序列中");
            }
            robot.Dispose();
        }

        private static void Pause_And_Stop_Work()
        {
            var robot = new FakeRobotController();
            var io = new FakeIoService();
            var palletCfg = new PalletConfig { TaskSpeedPercent = 30, MagnetOnDelayMs = 5, MagnetOffDelayMs = 5, MagnetIoEnabled = true };
            palletCfg.SafeZone = new SafetyZone { XMin = -5000, XMax = 5000, YMin = -5000, YMax = 5000, ZMin = -5000, ZMax = 5000 };
            var ioCfg = new IoConfig { DoMagnet = "DO_Magnet" };

            var runner = new PalletTaskRunner(robot, io, palletCfg, ioCfg, new TestLog());
            {
                var done = new ManualResetEventSlim(false);
                runner.Finished += (s, msg) => done.Set();

                robot.Connect();
                robot.EnableServo();
                runner.LoadScript(MakeScript(10));
                runner.Start();

                runner.Pause();
                Assert.Equal(TaskRunState.Paused, runner.State, "暂停生效");
                Thread.Sleep(300);
                int pausedDone = runner.Stats.DoneCount;
                runner.Resume();
                Assert.Equal(TaskRunState.Running, runner.State, "恢复生效");

                runner.Stop();
                done.Wait(TimeSpan.FromSeconds(30));
                Assert.Equal(TaskRunState.Stopped, runner.State, "停止生效");
                Assert.True(runner.Stats.DoneCount < 10, "提前停止则未跑完");
                Assert.True(runner.Stats.DoneCount >= pausedDone, "停止前完成数不回退");
            }
            robot.Dispose();
        }
    }
}
