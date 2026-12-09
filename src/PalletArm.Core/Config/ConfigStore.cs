using System;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using PalletArm.Core.Logging;

namespace PalletArm.Core.Config
{
    /// <summary>
    /// 配置文件加载器。JSON 与强类型互转（System.Web.Extensions 的 JavaScriptSerializer，随 .NET Framework 4.8 自带，零 NuGet）。
    /// 载入任何含密码的配置后，日志输出必须经 LogRedact.Mask 脱敏。
    /// </summary>
    public static class ConfigStore
    {
        private static readonly JavaScriptSerializer Serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

        /// <summary>从 JSON 文件载入配置并校验（字段名大小写不敏感）。</summary>
        public static T Load<T>(string path) where T : class, new()
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("配置文件不存在: " + path + "（请在 config 目录下按模板创建）");

            var json = File.ReadAllText(path, Encoding.UTF8);
            T cfg;
            try
            {
                cfg = Serializer.Deserialize<T>(json);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("配置 JSON 解析失败: " + path + " -> " + ex.Message, ex);
            }
            if (cfg == null) throw new InvalidDataException("配置 JSON 为空: " + path);

            var validate = cfg.GetType().GetMethod("Validate");
            if (validate != null)
            {
                try { validate.Invoke(cfg, null); }
                catch (Exception ex) { throw new InvalidDataException("配置校验失败: " + ex.InnerException?.Message, ex); }
            }
            return cfg;
        }

        /// <summary>序列化保存（用于从 UI 回写配置）。</summary>
        public static void Save<T>(T cfg, string path)
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, Serializer.Serialize(cfg), Encoding.UTF8);
        }
    }
}
