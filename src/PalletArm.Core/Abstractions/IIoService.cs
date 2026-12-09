using System.Collections.Generic;

namespace PalletArm.Core.Abstractions
{
    /// <summary>
    /// 控制器 IO 抽象。信号名必须来自控制器 IO 组态（可用 ListSignalNames 枚举校验），不要写死地址。
    /// </summary>
    public interface IIoService
    {
        /// <summary>读 DI（1=通，0=断）。信号不存在或读取失败抛异常。</summary>
        bool ReadInput(string signalName);

        /// <summary>写 DO。</summary>
        void WriteOutput(string signalName, bool value);

        /// <summary>
        /// 在运动到某条路径的百分比处自动触发 IO（MPSDK 原生能力 MP_SetIOTriggerDuringMotion，V2.2.0+）。
        /// 仅在实时运动模式下生效；磁吸吸/放优先用它，比上位机掐时间可靠。
        /// TODO 待真机验证触发行为。
        /// </summary>
        void TriggerIoOnPath(int pathId, double percent, string signalName, bool value);

        /// <summary>枚举控制器 IO 组态中的信号名（DI/DO），用于配置校验。</summary>
        IReadOnlyList<string> ListSignalNames(bool isInput);
    }
}
