using System;
using PalletArm.Core.Logging;

namespace PalletArm.Tests
{
    /// <summary>测试日志：Error 时直接失败用例更醒目，其余静默</summary>
    public sealed class TestLog : ILog
    {
#pragma warning disable 67
        public event Action<LogLevel, DateTime, string> Line;
#pragma warning restore 67

        public void Debug(string msg) { }
        public void Info(string msg) { }
        public void Warn(string msg) { System.Console.WriteLine("  [WARN] " + msg); }
        public void Error(string msg) { System.Console.WriteLine("  [ERR ] " + msg); }
    }
}
