using System;

namespace PalletArm.Core.Config
{
    /// <summary>
    /// 机器人连接配置（config/robot.json）。
    /// 安全要求：密码只存在配置文件里（本类字段默认为空），绝不写进代码，日志必须脱敏（LogRedact.Mask）。
    /// </summary>
    public sealed class RobotConfig
    {
        /// <summary>控制器 IP</summary>
        public string Ip = "192.168.2.64";

        /// <summary>控制器端口（指令服务器）</summary>
        public int Port = 9000;

        /// <summary>用户类型：PROGRAMMER（示教员）/ ADMINISTRATOR 等，按 SDK E_MP_USER_TYPE 枚举</summary>
        public string UserType = "PROGRAMMER";

        /// <summary>现场密码（由 config/robot.json 提供，代码内不存默认值）</summary>
        public string Password = "";

        /// <summary>出厂密码兜底（现场密码未改时使用；由配置文件提供，留空则不兜底）</summary>
        public string FactoryPassword = "";

        /// <summary>全局速度百分比 1..100</summary>
        public int DefaultSpeedPercent = 50;

        /// <summary>单段运动到位超时 ms</summary>
        public int MoveTimeoutMs = 30000;

        /// <summary>下发后等待 IN_ACTION 的窗口 ms</summary>
        public int MotionStartWindowMs = 2000;

        /// <summary>到位判定容差 mm（短行程在订阅周期内完成时复核用）</summary>
        public double PoseToleranceMm = 1.0;

        /// <summary>断线后自动重连一次</summary>
        public bool AutoReconnectOnce = true;

        /// <summary>订阅周期 ms（状态推送）</summary>
        public int SubscribePeriodMs = 1000;

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(Ip)) throw new ArgumentException("robot.json: ip 不能为空");
            if (Port <= 0 || Port > 65535) throw new ArgumentException("robot.json: port 非法");
            if (DefaultSpeedPercent < 1 || DefaultSpeedPercent > 100)
                throw new ArgumentException("robot.json: defaultSpeedPercent 必须在 1..100");
            if (MoveTimeoutMs < 1000) throw new ArgumentException("robot.json: moveTimeoutMs 至少 1000ms");
        }
    }
}
