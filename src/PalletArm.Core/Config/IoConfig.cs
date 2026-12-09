namespace PalletArm.Core.Config
{
    /// <summary>
    /// IO 信号名配置（config/io.json）。名字必须来自控制器 IO 组态
    /// （MP_GetConfigIOSignalNameList 可枚举校验），不要写死地址。
    /// </summary>
    public sealed class IoConfig
    {
        /// <summary>磁吸吸盘 DO（吸/放）</summary>
        public string DoMagnet = "DO_Magnet";

        /// <summary>传送带：料到位 DI</summary>
        public string DiBoxAtStop = "DI_BoxAtStop";

        /// <summary>传送带：启动 DO</summary>
        public string DoConvStart = "DO_ConvStart";

        /// <summary>传送带：停止 DO</summary>
        public string DoConvStop = "DO_ConvStop";

        /// <summary>IO 握手轮询周期 ms（20-50）</summary>
        public int PollIntervalMs = 50;

        public void Validate()
        {
            if (string.IsNullOrWhiteSpace(DoMagnet)) throw new System.ArgumentException("io.json: doMagnet 不能为空");
            if (PollIntervalMs < 20 || PollIntervalMs > 200) throw new System.ArgumentException("io.json: pollIntervalMs 建议 20-200ms");
        }
    }
}
