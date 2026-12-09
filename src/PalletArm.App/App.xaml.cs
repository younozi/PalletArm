using System;
using System.Threading;
using System.Windows;
using PalletArm.App.Services;

namespace PalletArm.App
{
    /// <summary>
    /// 应用入口。陷阱 #10：双开实例 = 双客户端抢控制权，SDK 侧一个连接会被另一个顶掉，
    /// 现象是"时好时坏"——启动时用命名互斥量禁止多开。
    /// </summary>
    public partial class App : Application
    {
        private static readonly Mutex SingleInstanceMutex =
            new Mutex(false, "Global\\PalletArm_SingleInstance_Mutex");

        protected override void OnStartup(StartupEventArgs e)
        {
            bool granted = false;
            try { granted = SingleInstanceMutex.WaitOne(0, false); }
            catch (AbandonedMutexException) { granted = true; }

            if (!granted)
            {
                MessageBox.Show("PalletArm 已在运行中（本程序禁止多开：双客户端会互相抢占机器人控制权）。",
                    "PalletArm", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown();
                return;
            }

            // 全局兜底：未处理异常必须落文件（现场排障），并提示用户
            DispatcherUnhandledException += (s, args) =>
            {
                AppLog.Current?.Error("未处理异常: " + args.Exception);
                MessageBox.Show("发生未处理异常:\n" + args.Exception.Message +
                                "\n\n详细信息见日志目录 logs\\。", "PalletArm",
                    MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            };

            base.OnStartup(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { SingleInstanceMutex.ReleaseMutex(); } catch { }
            base.OnExit(e);
        }
    }
}
