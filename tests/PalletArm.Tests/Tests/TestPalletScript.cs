using System;
using System.IO;
using PalletArm.Tests.Core;
using PalletArm.Core.Models;

namespace PalletArm.Tests
{
    /// <summary>剧本 JSON 解析测试（对齐 GOPT 既有输出格式）</summary>
    public static class TestPalletScript
    {
        public static void RunAll()
        {
            Parse_Gopt_Format();
            Parse_Bad_Json_Throws();
        }

        private static void Parse_Gopt_Format()
        {
            var path = Path.Combine(Path.GetTempPath(), "palletarm_test_script.json");
            File.WriteAllText(path, @"
{
  ""name"": ""gopt_run_33"",
  ""container"": { ""L"": 10, ""W"": 10, ""H"": 10 },
  ""cellMm"": 100,
  ""items"": [
    { ""index"": 1, ""l"": 5, ""w"": 4, ""h"": 5, ""x1"": 0, ""y1"": 0, ""z1"": 0, ""rot"": 1 },
    { ""index"": 2, ""l"": 5, ""w"": 4, ""h"": 5, ""x1"": 5, ""y1"": 0, ""z1"": 0, ""rot"": 0 },
    { ""index"": 3, ""l"": 4, ""w"": 5, ""h"": 4, ""x1"": 0, ""y1"": 5, ""z1"": 0, ""rot"": 1 }
  ]
}");
            var script = PalletScript.LoadFromJsonFile(path);
            Assert.Equal("gopt_run_33", script.Name, "剧本名");
            Assert.Equal(3, script.Items.Count, "件数");
            Assert.Equal(100, script.CellMm, "格距");
            Assert.Equal(10, script.Container.L, "容器 L");
            Assert.Equal(1, script.Items[0].Rot, "件1 rot");
            Assert.Equal(5, script.Items[1].X1, "件2 x1");
            File.Delete(path);
        }

        private static void Parse_Bad_Json_Throws()
        {
            var path = Path.Combine(Path.GetTempPath(), "palletarm_test_bad.json");
            File.WriteAllText(path, "{ not valid json !!!");
            Assert.Throws<InvalidDataException>(
                () => PalletScript.LoadFromJsonFile(path), "坏 JSON 必须抛 InvalidDataException");
            File.Delete(path);

            Assert.Throws<FileNotFoundException>(
                () => PalletScript.LoadFromJsonFile(@"Z:\不存在\no_such.json"), "缺文件必须抛 FileNotFoundException");
        }
    }
}
