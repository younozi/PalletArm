using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PalletArm.Core.Geometry;

namespace PalletArm.Core.Abstractions
{
    /// <summary>视觉检测到的箱子（相机坐标系或已变换到基坐标系，取决于实现约定）</summary>
    public sealed class DetectedBox
    {
        public Pose Pose = new Pose();     // 箱中心位姿
        public Vec3 SizeLwh = new Vec3();  // 长宽高 mm（未旋转的原始尺寸）
        public double Confidence;          // 置信度 0..1
    }

    /// <summary>
    /// 3D 视觉源抽象。MPSDK 不提供任何视觉/点云接口（已核对头文件），本接口是为外部相机预留的接入点。
    /// </summary>
    public interface IVisionSource
    {
        string Name { get; }
        bool IsAvailable { get; }

        /// <summary>采集一次，返回检测到的箱子列表。</summary>
        Task<IReadOnlyList<DetectedBox>> CaptureAsync(CancellationToken ct);
    }

    /// <summary>传送带事件参数</summary>
    public sealed class ConveyorBoxEventArgs : EventArgs
    {
        public DateTime ArrivedUtc = DateTime.UtcNow;
        public string SignalName = "";
    }

    /// <summary>
    /// 传送带抽象。MPSDK 无传送带跟踪/编码器同步/外部轴运动接口（szExjnt 仅用于读状态），
    /// 因此传送带只做「上位机 ↔ PLC 的 IO 握手」或 TCP 协议（见 PalletArm.Conveyor）。
    /// </summary>
    public interface IConveyor
    {
        string Name { get; }
        bool IsRunning { get; }

        /// <summary>等料到位（DI_BoxAtStop 置通）。</summary>
        Task<bool> WaitBoxReadyAsync(int timeoutMs, CancellationToken ct);

        /// <summary>请求送料（置位 DO_ConvStart）。</summary>
        Task RequestFeedAsync(CancellationToken ct);

        /// <summary>停止传送带（置位 DO_ConvStop）。</summary>
        Task StopAsync(CancellationToken ct);

        event EventHandler<ConveyorBoxEventArgs> BoxArrived;
    }
}
