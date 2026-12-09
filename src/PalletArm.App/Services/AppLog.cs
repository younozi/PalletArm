using System;
using System.IO;
using System.Text;
using PalletArm.Core.Logging;

namespace PalletArm.App.Services
{
    /// <summary>
    /// 应用日志：同时写文件（logs\palletarm_YYYYMMDD.log）与 UI（经 Line 事件）。
    /// SDK 调用全部经过这里，现场排障靠它（MpsdkSession.Call 会自动记录）。
    /// </summary>
    public sealed class AppLog : ILog
    {
        private static AppLog _current;
        public static AppLog Current
        {
            get { return _current; }
        }

        private readonly object _fileLock = new object();
        private readonly string _logDir;
        private readonly string _filePrefix;

        public event Action<LogLevel, DateTime, string> Line;

        public AppLog(string logDir, string filePrefix = "palletarm")
        {
            _logDir = logDir;
            _filePrefix = filePrefix;
            _current = this;
        }

        public string LogDirectory => _logDir;

        public void Debug(string msg) => Write(LogLevel.Debug, msg);
        public void Info(string msg) => Write(LogLevel.Info, msg);
        public void Warn(string msg) => Write(LogLevel.Warn, msg);
        public void Error(string msg) => Write(LogLevel.Error, msg);

        private void Write(LogLevel level, string msg)
        {
            var now = DateTime.Now;
            try
            {
                if (!Directory.Exists(_logDir)) Directory.CreateDirectory(_logDir);
                var file = Path.Combine(_logDir, string.Format("{0}_{1:yyyyMMdd}.log", _filePrefix, now));
                lock (_fileLock)
                {
                    File.AppendAllText(file,
                        string.Format("{0:yyyy-MM-dd HH:mm:ss.fff} [{1}] {2}\r\n", now, level, msg), Encoding.UTF8);
                }
            }
            catch
            {
                // 日志失败不能影响业务
            }
            Line?.Invoke(level, now, msg);
        }
    }
}
