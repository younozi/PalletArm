using System;
using System.Threading;
using System.Threading.Tasks;
using PalletArm.Core.Abstractions;

namespace PalletArm.Conveyor
{
    /// <summary>
    /// TCP 传送带【骨架】：走 TCP JSON，留给以后带编码器跟踪的线体。
    /// 协议建议：{"cmd":"requestFeed"} / {"cmd":"waitBox","timeoutMs":5000} / {"cmd":"stop"}，
    /// 回复 {"ok":true,"boxReady":false,...}。接真线体时只需改本项目本文件 + config/io.json 的 tcp 配置节。
    /// </summary>
    public sealed class TcpConveyor : IConveyor
    {
        private readonly string _host;
        private readonly int _port;

        public TcpConveyor(string host, int port)
        {
            _host = host;
            _port = port;
        }

        public string Name => "TcpConveyor(" + _host + ":" + _port + ")";
        public bool IsRunning => false; // 接入后由线体状态回包决定

        public Task RequestFeedAsync(CancellationToken ct)
            => throw new NotImplementedException("TcpConveyor 为预留骨架：接真线体时实现（JSON over TCP）");

        public Task<bool> WaitBoxReadyAsync(int timeoutMs, CancellationToken ct)
            => throw new NotImplementedException("TcpConveyor 为预留骨架：接真线体时实现");

        public Task StopAsync(CancellationToken ct)
            => throw new NotImplementedException("TcpConveyor 为预留骨架：接真线体时实现");

#pragma warning disable 67
        public event EventHandler<ConveyorBoxEventArgs> BoxArrived;
#pragma warning restore 67
    }
}
