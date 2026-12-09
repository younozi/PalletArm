using System;
using PalletArm.Core.Config;
using PalletArm.Core.Logging;
using PalletArm.Mpsdk.Callbacks;
using PalletArm.Mpsdk.Interop;

namespace PalletArm.Mpsdk
{
    /// <summary>
    /// MPSDK V2.1.2 会话生命周期：创建句柄 → 注册回调 → 连接 → 订阅状态 → 抢控制权 → 切用户 → 消警 → 切工作模式。
    /// V2.1.2 关键差异（对照 V2.3）：
    ///   - 回调必须在连接【前】通过 MP_SetUserCallback 注册（V2.3 是连接后订阅）；
    ///   - 连接字符串为 "IP:端口" 整串（MP_ConnectCtrlWithIP）；
    ///   - MP_SwitchUser 需要用户名+密码+类型三元组（V2.3 只传密码）；
    ///   - 断开为 MP_DisConnectCTRL（大写 CTRL 结尾）。
    /// 上电（MP_SetMotorOn）属于「能动」操作，由 MpsdkRobotController.EnableServo 触发。
    /// 收尾必须幂等（陷阱 #8）：MP_SetMotorOff → MP_ReleaseControlAccess → MP_DisConnectCTRL → MP_DestroyHandle，
    /// 用 _disposed 标志防止二次释放；异常路径也不跳过（陷阱 #9）。
    /// </summary>
    public sealed class MpsdkSession : IDisposable
    {
        private readonly RobotConfig _cfg;
        private readonly ILog _log;
        private IntPtr _handle = IntPtr.Zero;
        private bool _disposed;
        private bool _connected;
        private bool _controlOwned;

        // delegate 长期持有防 GC（V2.1.2 无托管封装，回调走裸委托）
        private readonly Mp212.MP_CommonCallBack _alarmCb;
        private readonly Mp212.MP_CommonCallBack _motionCb;
        private readonly Mp212.MP_CommonCallBack _connectCb;

        public RobotStatusCallback StatusCallback { get; } = new RobotStatusCallback();
        public AlarmCallback AlarmHandler { get; } = new AlarmCallback();
        public MotionStateCallback MotionStateHandler { get; } = new MotionStateCallback();

        public IntPtr Handle => _handle;
        public bool IsConnected => _connected && _handle != IntPtr.Zero;

        public MpsdkSession(RobotConfig cfg, ILog log)
        {
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _log = log ?? throw new ArgumentNullException(nameof(log));

            _alarmCb = (user, data, len) => AlarmHandler.OnData(data, len);
            _motionCb = (user, data, len) => MotionStateHandler.OnData(data, len);
            _connectCb = (user, data, len) =>
            {
                // 连接状态周期推送（约 1s 一次）：只做轻量记录，不抛异常、不碰 UI。
                // Debug 级别避免刷屏（2026-11-18 真机日志确认每秒一条）。
                try { _log.Debug(string.Format("[MPSDK] 连接状态回调推送（pData={0}, nLen={1}）", data, len)); }
                catch { }
            };
        }

        private readonly object _apiLock = new object();   // 串行化所有主动 SDK 调用（查询线程与运动线程并发防护）

        /// <summary>统一 SDK 调用入口：记录 函数名 + 返回值 + 本地中文释义。quiet=true 时不打成功日志（高频轮询防刷屏）。</summary>
        public long Call(string apiName, Func<long> api, bool quiet = false)
        {
            long ret;
            lock (_apiLock) { ret = api(); }
            if (ret == Mp212.MP_SUCCESS)
            {
                if (!quiet)
                    _log.Debug(string.Format("[MPSDK] {0} -> SUCCESS(0x{1:X})", apiName, ret));
            }
            else
            {
                _log.Error(string.Format("[MPSDK] {0} -> FAIL(0x{1:X}) {2}", apiName, ret, TranslateError(ret)));
            }
            return ret;
        }

        /// <summary>外部代码块与 Call 共用同一把锁（多步 SDK 调用原子段）。</summary>
        public void ApiLock(Action body) { lock (_apiLock) body(); }

        /// <summary>
        /// 错误码 → 中文释义。V2.1.2 头文件无 MP_GetErrorCodeInfo 接口，全部走本地兜底表；
        /// 未收录的错误码请查 runtime 同目录的 SDK 文档或 MP_Public_Error.h。
        /// </summary>
        public string TranslateError(long errorCode)
        {
            string local;
            if (FallbackErrors.TryGetValue(errorCode, out local)) return local;
            return string.Format("0x{0:X}（本地释义表未收录，详见 MP_Public_Error.h）", errorCode);
        }

        /// <summary>本地兜底释义表（MP_Public_Error.h 摘录，重点覆盖网络/运动类）</summary>
        private static readonly System.Collections.Generic.Dictionary<long, string> FallbackErrors =
            new System.Collections.Generic.Dictionary<long, string>
        {
            { 0x20002, "网络连接服务器失败（查：IP 是否为示教器显示的控制器 IP、网线、同网段、防火墙；另确认示教器通讯方式已切到 Socket）" },
            { 0x20004, "未连接控制器" },
            { 0x2000A, "网络断开连接" },
            { 0x70002, "连接控制器失败" },
            { 0x80002, "指定的回调函数类型不存在" },
            { 0x80003, "连接信息不存在" },
            { 0x90001, "机械臂已停止" },
            { 0x90002, "实时运动检测开始超时" },
            { 0x90003, "实时运动等待停止超时" },
            { 0x90004, "实时运动暂停" },
            { 0x10002, "句柄为空/无效" },
            { 0x10004, "参数非法（检查结构体字段取值范围）" },
            // SDK 类错误（MP_Public_Error.h:524-532，实测 2026-11-18 真机出现 0x82178005）
            { 0x82178001, "不支持的功能" },
            { 0x82178003, "权限错误" },
            { 0x82178004, "参数错误" },
            { 0x82178005, "指令执行失败（抢控制权时报此码：最常见原因是示教器正持有控制权，请在示教器上释放控制权/退出登录后重试）" },
            { 0x82178006, "示教器屏蔽状态" },
            { 0x82178007, "用户离线" },
            { 0x82178009, "非控制权用户" },
            { 0x8217800A, "系统控制员离线" },
            { 0x8217800B, "SDK 协议版本不支持" },
        };

        /// <summary>建立连接并完成初始化序列（顺序不能变，SDK_NOTES §1）。返回后未上电。</summary>
        public void Connect()
        {
            if (_connected) return;

            _handle = Mp212.MP_CreateHandle();
            if (_handle == IntPtr.Zero)
                throw new InvalidOperationException("MP_CreateHandle 失败（返回空句柄）");

            // 1) 连接前注册回调（V2.1.2 纪律：回调必须先于连接）
            Check(Call("MP_SetUserCallback(ALARM)", () =>
                Mp212.MP_SetUserCallback(_handle, Mp212.MP_CALLBACK_FUN_ALARM, _alarmCb, IntPtr.Zero)), "注册报警回调");
            Check(Call("MP_SetUserCallback(MOTION_STATE)", () =>
                Mp212.MP_SetUserCallback(_handle, Mp212.MP_CALLBACK_FUN_MOTION_STATE, _motionCb, IntPtr.Zero)), "注册运动状态回调");
            Call("MP_SetUserCallback(CONNECT_STATUS)", () =>
                Mp212.MP_SetUserCallback(_handle, Mp212.MP_CALLBACK_FUN_CONNECT_STATUS, _connectCb, IntPtr.Zero)); // 非致命，尽力注册

            // 2) 连接控制器（字符串整串 "IP:端口"）
            Check(Call("MP_ConnectCtrlWithIP", () =>
                Mp212.MP_ConnectCtrlWithIP(_handle, _cfg.Ip + ":" + _cfg.Port)), "连接控制器");
            _connected = true;

            // 3) 订阅机器人状态（uPublishTime ms 一次）
            Check(Call("MP_SubscribeRobotStatusMsg", () =>
                Mp212.MP_SubscribeRobotStatusMsg(_handle, (uint)_cfg.SubscribePeriodMs, StatusCallback.Delegate, IntPtr.Zero)),
                "订阅机器人状态");

            // 4) 抢控制权（同一台控制器同时只能有一个客户端持有；示教器也占控制权）
            long ctrlRet = Call("MP_RequestControlAccess", () => Mp212.MP_RequestControlAccess(_handle));
            if (ctrlRet != Mp212.MP_SUCCESS)
            {
                throw new MpsdkException(string.Format(
                    "连接成功，但抢控制权失败: 0x{0:X} {1}\n【最常见原因】示教器正持有控制权——请到示教器界面释放控制权（或退出示教器登录），再回到上位机点“连接”。",
                    ctrlRet, TranslateError(ctrlRet)), ctrlRet);
            }
            _controlOwned = true;

            // 5) 切用户（V2.1.2 需要用户名+密码+类型；密码绝不入日志）
            string userName = MapUserName(_cfg.UserType);
            int userType = MapUserType(_cfg.UserType);
            var ui = new Mp212.ST_USER_INFO { szUserName = userName, szUserPwd = _cfg.Password, eUserType = userType };
            long userRet = Call("MP_SwitchUser", () => Mp212.MP_SwitchUser(_handle, ref ui));
            if (userRet != Mp212.MP_SUCCESS && !string.IsNullOrEmpty(_cfg.FactoryPassword))
            {
                _log.Warn("现场密码切换用户失败，尝试出厂密码（结果仅记录成败，不记录密码）");
                ui.szUserPwd = _cfg.FactoryPassword;
                userRet = Call("MP_SwitchUser", () => Mp212.MP_SwitchUser(_handle, ref ui));
            }
            Check(userRet, "切换用户（" + userName + "）");

            // 6) 消警
            Check(Call("MP_EliminateAllAlarm", () => Mp212.MP_EliminateAllAlarm(_handle)), "消除所有报警");

            // 7) 工作模式：手动低速（示教）
            Check(Call("MP_SetWorkMode", () =>
                Mp212.MP_SetWorkMode(_handle, Mp212.MP_WORKING_MODE_MANUAL_LS)), "设置工作模式(手动低速)");

            _log.Info(string.Format("已连接控制器 {0}:{1}，SDK={2}（未上电）",
                _cfg.Ip, _cfg.Port, Mp212.GetSdkVersion()));
        }

        /// <summary>配置 UserType → V2.1.2 用户名（与示教器登录名一致）</summary>
        private static string MapUserName(string userType)
        {
            switch ((userType ?? "").Trim().ToUpperInvariant())
            {
                case "ADMIN": return "administrator";
                case "OPERATOR": return "operator";
                default: return "programmer";
            }
        }

        private static int MapUserType(string userType)
        {
            switch ((userType ?? "").Trim().ToUpperInvariant())
            {
                case "ADMIN": return Mp212.MP_USER_ADMIN;
                case "OPERATOR": return Mp212.MP_USER_OPERATOR;
                default: return Mp212.MP_USER_PROGRAMMER;
            }
        }

        /// <summary>断开连接（幂等）。逆序收尾，任何分支不跳过。</summary>
        public void Disconnect()
        {
            if (!_connected && _handle == IntPtr.Zero) return;

            if (_handle != IntPtr.Zero)
            {
                if (_controlOwned)
                {
                    Call("MP_ReleaseControlAccess", () => Mp212.MP_ReleaseControlAccess(_handle));
                    _controlOwned = false;
                }
                if (_connected)
                {
                    Call("MP_DisConnectCTRL", () => Mp212.MP_DisConnectCTRL(_handle));
                    _connected = false;
                }
            }
            _log.Info("已断开控制器");
        }

        /// <summary>供 RobotController 在异常/退出路径统一调用的收尾（幂等）。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (_handle != IntPtr.Zero && _connected)
                {
                    Call("MP_SetMotorOff", () => Mp212.MP_SetMotorOff(_handle));   // 异常路径不下电 = 陷阱 #9
                    if (_controlOwned) Call("MP_ReleaseControlAccess", () => Mp212.MP_ReleaseControlAccess(_handle));
                    Call("MP_DisConnectCTRL", () => Mp212.MP_DisConnectCTRL(_handle));
                }
            }
            finally
            {
                if (_handle != IntPtr.Zero)
                {
                    Call("MP_DestroyHandle", () => Mp212.MP_DestroyHandle(_handle));
                    _handle = IntPtr.Zero;
                }
                _connected = false;
                _controlOwned = false;
            }
        }

        private void Check(long ret, string what)
        {
            if (ret != Mp212.MP_SUCCESS)
                throw new MpsdkException(string.Format("{0} 失败: 0x{1:X} {2}", what, ret, TranslateError(ret)), ret);
        }
    }

    /// <summary>MPSDK 操作异常（携带原始错误码）</summary>
    public sealed class MpsdkException : Exception
    {
        public long ErrorCode { get; }
        public MpsdkException(string message, long errorCode) : base(message) { ErrorCode = errorCode; }
    }
}
