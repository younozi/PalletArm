using System;
using System.IO;
using PalletArm.Core.Config;
using PalletArm.Core.Logging;
using PalletArm.Tests.Core;

namespace PalletArm.Tests
{
    /// <summary>配置加载/校验/JSON 往返测试</summary>
    public static class TestConfig
    {
        public static void RunAll()
        {
            Load_And_Validate();
            Invalid_Values_Rejected();
            Save_RoundTrip();
        }

        private static void Load_And_Validate()
        {
            var path = Path.Combine(Path.GetTempPath(), "palletarm_test_robot.json");
            File.WriteAllText(path, @"
{
  ""_说明"": ""连接配置"",
  ""ip"": ""192.168.2.64"",
  ""port"": 9000,
  ""userType"": ""PROGRAMMER"",
  ""password"": ""secret-do-not-log"",
  ""defaultSpeedPercent"": 50,
  ""moveTimeoutMs"": 30000
}");
            var cfg = ConfigStore.Load<RobotConfig>(path);
            Assert.Equal("192.168.2.64", cfg.Ip, "ip");
            Assert.Equal(9000, cfg.Port, "port");
            Assert.Equal("PROGRAMMER", cfg.UserType, "userType（大小写不敏感匹配）");
            Assert.Equal(50, cfg.DefaultSpeedPercent, "速度");
            File.Delete(path);

            // 密码脱敏（陷阱 #5）
            var masked = LogRedact.Mask("secret-do-not-log", "连接失败: 密码 secret-do-not-log 错误");
            Assert.False(masked.Contains("secret-do-not-log"), "密码必须被脱敏");
            Assert.True(masked.Contains("***"), "脱敏替换为 ***");
        }

        private static void Invalid_Values_Rejected()
        {
            var path = Path.Combine(Path.GetTempPath(), "palletarm_test_bad_robot.json");
            File.WriteAllText(path, "{ \"ip\": \"\", \"port\": 9000 }");
            Assert.Throws<InvalidDataException>(() => ConfigStore.Load<RobotConfig>(path), "ip 为空必须校验失败");
            File.Delete(path);

            var path2 = Path.Combine(Path.GetTempPath(), "palletarm_test_bad_pallet.json");
            File.WriteAllText(path2, "{ \"taskSpeedPercent\": 300 }");
            Assert.Throws<InvalidDataException>(() => ConfigStore.Load<PalletConfig>(path2), "taskSpeedPercent>100 必须校验失败");
            File.Delete(path2);
        }

        private static void Save_RoundTrip()
        {
            var path = Path.Combine(Path.GetTempPath(), "palletarm_test_io_roundtrip.json");
            var cfg = new IoConfig { DoMagnet = "DO_Magnet_X", PollIntervalMs = 50 };
            ConfigStore.Save(cfg, path);
            var loaded = ConfigStore.Load<IoConfig>(path);
            Assert.Equal("DO_Magnet_X", loaded.DoMagnet, "JSON 往返 doMagnet");
            Assert.Equal(50, loaded.PollIntervalMs, "JSON 往返 pollIntervalMs");
            File.Delete(path);
        }
    }
}
