using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PalletArm.Core.Abstractions;

namespace PalletArm.Vision
{
    /// <summary>
    /// 通用 TCP 视觉适配器【骨架，建议默认写这个】：JSON over TCP。
    /// 协议约定（建议）：本机作为 TCP 客户端连接视觉工控机，发送 {"cmd":"capture"}，
    /// 收到 {"boxes":[{...同 ManualVisionSource 格式...}]}。
    /// 通用性最好：任何能出 JSON 的检测端（海康/梅卡曼德/自研）都能接。
    /// 接入真设备时只需改本项目：本文件实现 CaptureAsync + config/vision.json 配 tcpHost/tcpPort/handEyeMatrix。
    /// </summary>
    public sealed class TcpVisionSource : IVisionSource
    {
        private readonly string _host;
        private readonly int _port;

        public TcpVisionSource(string host, int port)
        {
            _host = host;
            _port = port;
        }

        public string Name => "TcpVision";
        public bool IsAvailable => false; // 接入后改为 socket 连通性判断

        public Task<IReadOnlyList<DetectedBox>> CaptureAsync(CancellationToken ct)
        {
            throw new NotImplementedException("TCP 视觉适配器为预留骨架：接真设备时实现本方法（JSON over TCP）");
        }
    }
}
