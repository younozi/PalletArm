using System;
using System.Linq;
using System.Reflection;
using PalletArm.Tests.Core;

namespace PalletArm.Tests
{
    /// <summary>
    /// 测试跑批入口（控制台，无外部框架）。exit code 0 = 全过。
    /// 运行：PalletArm.Tests.exe
    /// </summary>
    internal static class Program
    {
        private static int _passed;
        private static int _failed;

        private static int Main()
        {
            Console.WriteLine("=== PalletArm 单元测试（FakeRobot 剧本回放 + 坐标换算比对） ===");
            Console.WriteLine("运行身份: {0}-bit, {1}", Environment.Is64BitProcess ? "64" : "32", Environment.Version);
            Console.WriteLine();

            var suites = new (string Name, Action Run)[]
            {
                ("PalletGrid 剧本→位姿换算", TestPalletGrid.RunAll),
                ("PalletScript 剧本 JSON 解析", TestPalletScript.RunAll),
                ("PickPlaceSequencer 八段编排", TestPickPlaceSequencer.RunAll),
                ("Config 配置加载/校验/脱敏", TestConfig.RunAll),
                ("FakeRobot 全流程剧本回放", TestScriptReplay.RunAll),
                ("GOPT 算法接入（模式A批量 + 模式B在线）", TestGoptPlanner.RunAll),
            };

            foreach (var suite in suites)
            {
                Console.WriteLine("---- {0} ----", suite.Name);
                try
                {
                    suite.Run();
                    _passed++;
                    Console.WriteLine("[PASS] {0}", suite.Name);
                }
                catch (AssertFailedException ex)
                {
                    _failed++;
                    Console.WriteLine("[FAIL] {0}: {1}", suite.Name, ex.Message);
                }
                catch (Exception ex)
                {
                    _failed++;
                    Console.WriteLine("[FAIL] {0}: 未预期异常 {1}: {2}", suite.Name, ex.GetType().Name, ex.Message);
                }
                Console.WriteLine();
            }

            Console.WriteLine("=== 结果: {0} 个套件通过, {1} 个失败 (共 {2}) ===", _passed, _failed, suites.Length);
            return _failed == 0 ? 0 : 1;
        }
    }
}
