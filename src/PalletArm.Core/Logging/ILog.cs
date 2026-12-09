using System;

namespace PalletArm.Core.Logging
{
    /// <summary>日志级别</summary>
    public enum LogLevel { Debug, Info, Warn, Error }

    /// <summary>
    /// 日志抽象。要求：所有 SDK 调用（函数名 + 返回值 + 错误码释义）落文件，供现场排障。
    /// </summary>
    public interface ILog
    {
        void Debug(string msg);
        void Info(string msg);
        void Warn(string msg);
        void Error(string msg);

        /// <summary>日志行事件（级别, 时间, 消息）。UI 订阅后自行切线程；注意回调线程勿做重活。</summary>
        event Action<LogLevel, DateTime, string> Line;
    }

    /// <summary>脱敏工具：密码绝不能进日志。</summary>
    public static class LogRedact
    {
        /// <summary>把文本中出现的敏感字符串替换为 ***。</summary>
        public static string Mask(string secret, string text)
        {
            if (string.IsNullOrEmpty(secret) || string.IsNullOrEmpty(text)) return text;
            return text.Replace(secret, "***");
        }
    }
}
