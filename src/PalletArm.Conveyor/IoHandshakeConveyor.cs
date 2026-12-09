using System;
using System.Threading;
using System.Threading.Tasks;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Logging;

namespace PalletArm.Conveyor
{
    /// <summary>
    /// 传送带 IO 握手实现【现在就能用的方案】：
    ///   RequestFeedAsync   → 置位 DO_ConvStart
    ///   WaitBoxReadyAsync  → 轮询 DI_BoxAtStop（周期 io.pollIntervalMs，20-50ms）
    ///   StopAsync          → 置位 DO_ConvStop
    /// 信号名来自控制器 IO 组态（MpsdkIoService.ListSignalNames 可校验），配置在 config/io.json。
    /// 注意：MPSDK 没有传送带跟踪/编码器同步/外部轴运动接口（szExjnt 只用于读状态），
    ///       带编码器的动态跟踪以后走 TcpConveyor 或升级 SDK，本类只做静态到位抓取。
    /// </summary>
    public sealed class IoHandshakeConveyor : IConveyor
    {
        private readonly IIoService _io;
        private readonly IoConfig _cfg;
        private readonly ILog _log;
        private volatile bool _lastReady;

        public IoHandshakeConveyor(IIoService io, IoConfig cfg, ILog log)
        {
            _io = io ?? throw new ArgumentNullException(nameof(io));
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public string Name => "IoHandshakeConveyor";

        /// <summary>运行状态以 DI/DO 组态为准；上位机侧只记录启动信号电平。</summary>
        public bool IsRunning { get; private set; }

        public async Task RequestFeedAsync(CancellationToken ct)
        {
            await Task.Run(() =>
            {
                _io.WriteOutput(_cfg.DoConvStart, true);
                IsRunning = true;
                _log.Info("[Conveyor] 请求送料: " + _cfg.DoConvStart + "=ON");
            }, ct).ConfigureAwait(false);
        }

        public async Task<bool> WaitBoxReadyAsync(int timeoutMs, CancellationToken ct)
        {
            return await Task.Run(() =>
            {
                var deadline = Environment.TickCount + timeoutMs;
                while (Environment.TickCount < deadline)
                {
                    ct.ThrowIfCancellationRequested();
                    bool ready;
                    try { ready = _io.ReadInput(_cfg.DiBoxAtStop); }
                    catch (Exception ex)
                    {
                        _log.Error("[Conveyor] 读 " + _cfg.DiBoxAtStop + " 失败: " + ex.Message);
                        throw;
                    }

                    if (ready && !_lastReady)
                    {
                        // 上升沿：箱到位
                        BoxArrived?.Invoke(this, new ConveyorBoxEventArgs { SignalName = _cfg.DiBoxAtStop });
                        _log.Info("[Conveyor] 料已到位 (" + _cfg.DiBoxAtStop + ")");
                    }
                    _lastReady = ready;
                    if (ready) return true;

                    Thread.Sleep(Math.Max(20, _cfg.PollIntervalMs));
                }
                _log.Warn("[Conveyor] 等料超时 " + timeoutMs + "ms");
                return false;
            }, ct).ConfigureAwait(false);
        }

        public async Task StopAsync(CancellationToken ct)
        {
            await Task.Run(() =>
            {
                _io.WriteOutput(_cfg.DoConvStop, true);
                _io.WriteOutput(_cfg.DoConvStart, false);
                IsRunning = false;
                _log.Info("[Conveyor] 已停止");
            }, ct).ConfigureAwait(false);
        }

        public event EventHandler<ConveyorBoxEventArgs> BoxArrived;
    }
}
