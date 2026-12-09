using System;

namespace PalletArm.Tests.Core
{
    /// <summary>断言失败异常</summary>
    public sealed class AssertFailedException : Exception
    {
        public AssertFailedException(string message) : base(message) { }
    }

    /// <summary>最小断言集（不引外部测试框架）</summary>
    public static class Assert
    {
        public static void True(bool condition, string message)
        {
            if (!condition) throw new AssertFailedException(message);
        }

        public static void False(bool condition, string message)
        {
            if (condition) throw new AssertFailedException(message);
        }

        public static void Equal<T>(T expected, T actual, string message)
        {
            if (!Equals(expected, actual))
                throw new AssertFailedException(string.Format("{0} 期望={1} 实际={2}", message, expected, actual));
        }

        /// <summary>浮点近似相等（mm/deg 级，1e-6 足够检出公式错误）</summary>
        public static void Near(double expected, double actual, string message, double eps = 1e-6)
        {
            if (Math.Abs(expected - actual) > eps)
                throw new AssertFailedException(string.Format("{0} 期望={1:F6} 实际={2:F6} 差={3:F9}", message, expected, actual, Math.Abs(expected - actual)));
        }

        public static void Throws<TEx>(Action action, string message) where TEx : Exception
        {
            try { action(); }
            catch (TEx) { return; }
            catch (Exception ex)
            {
                throw new AssertFailedException(string.Format("{0} 期望异常 {1}，实际 {2}", message, typeof(TEx).Name, ex.GetType().Name));
            }
            throw new AssertFailedException(message + " 期望异常 " + typeof(TEx).Name + "，但未抛出");
        }
    }
}
