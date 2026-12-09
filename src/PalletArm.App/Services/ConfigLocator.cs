using System;
using System.IO;

namespace PalletArm.App.Services
{
    /// <summary>
    /// 定位 config 目录：优先 exe 同级 config\，其次源码树根 config\（开发时 bin\x64\Debug 运行）。
    /// </summary>
    public static class ConfigLocator
    {
        public static string FindConfigDirectory()
        {
            var exeDir = AppContext.BaseDirectory;

            var candidate = Path.Combine(exeDir, "config");
            if (Directory.Exists(candidate)) return candidate;

            // bin\x64\Debug\ -> 项目\src\..\..\.. = 仓库根
            var dir = new DirectoryInfo(exeDir);
            for (int i = 0; i < 6 && dir != null; i++)
            {
                candidate = Path.Combine(dir.FullName, "config");
                if (Directory.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
            return Path.Combine(exeDir, "config"); // 兜底：报错时能看出期望路径
        }

        public static string ConfigFile(string name) => Path.Combine(FindConfigDirectory(), name);
    }
}
