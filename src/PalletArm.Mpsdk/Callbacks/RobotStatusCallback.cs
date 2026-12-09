using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PalletArm.Mpsdk.Interop;

namespace PalletArm.Mpsdk.Callbacks
{
    /// <summary>
    /// V2.1.2 机器人状态回调（SDK 线程触发）。纪律（SDK_NOTES §3）：
    ///   1) pData 由 SDK 以裸指针传入（ST_ROBOT_STATUS*），用 Marshal.PtrToStructure 解包，
    ///      nLen 与预期不符则丢弃并计数（结构体布局错位的防线）；
    ///   2) 只做反序列化 + 入 ConcurrentQueue，不碰 UI、不写日志、不抛异常；
    ///   3) 由 RobotController 的轮询线程取走。
    /// </summary>
    public sealed class RobotStatusCallback
    {
        private readonly ConcurrentQueue<Mp212.ST_ROBOT_STATUS> _queue = new ConcurrentQueue<Mp212.ST_ROBOT_STATUS>();
        private readonly Mp212.MP_CommonCallBack _delegate;

        /// <summary>转换失败次数（诊断用，仅计数）</summary>
        public int LenMismatchCount;

        /// <summary>收到的状态帧总数（诊断用）</summary>
        public int ReceivedCount;

        /// <summary>最后一帧的 nLen（诊断用，预期为 sizeof(ST_ROBOT_STATUS)=584）</summary>
        public int LastLen;

        public RobotStatusCallback()
        {
            _delegate = (user, data, len) => OnData(data, len);
        }

        /// <summary>传给 MP_SubscribeRobotStatusMsg 的 delegate（长期持有防 GC）</summary>
        public Mp212.MP_CommonCallBack Delegate { get { return _delegate; } }

        public void OnData(IntPtr data, int len)
        {
            try
            {
                ReceivedCount++;
                LastLen = len;
                if (data == IntPtr.Zero || len <= 0) { LenMismatchCount++; return; }
                var st = (Mp212.ST_ROBOT_STATUS)Marshal.PtrToStructure(data, typeof(Mp212.ST_ROBOT_STATUS));
                _queue.Enqueue(st);
            }
            catch
            {
                LenMismatchCount++;
                // 回调线程绝不抛异常
            }
        }

        public bool TryDequeue(out Mp212.ST_ROBOT_STATUS st) => _queue.TryDequeue(out st);
    }

    /// <summary>报警列表回调（SDK 线程触发），同样只入队。</summary>
    public sealed class AlarmCallback
    {
        private readonly ConcurrentQueue<Mp212.ST_ALARM_LIST> _queue = new ConcurrentQueue<Mp212.ST_ALARM_LIST>();

        public int LenMismatchCount;

        public void OnData(IntPtr data, int len)
        {
            try
            {
                if (data == IntPtr.Zero || len <= 0) { LenMismatchCount++; return; }
                var st = (Mp212.ST_ALARM_LIST)Marshal.PtrToStructure(data, typeof(Mp212.ST_ALARM_LIST));
                _queue.Enqueue(st);
            }
            catch
            {
                LenMismatchCount++;
            }
        }

        public bool TryDequeue(out Mp212.ST_ALARM_LIST st) => _queue.TryDequeue(out st);
    }

    /// <summary>实时运动队列状态回调（SDK 线程触发），同样只入队。</summary>
    public sealed class MotionStateCallback
    {
        private readonly ConcurrentQueue<Mp212.ST_MOTION_MOV_STATE> _queue = new ConcurrentQueue<Mp212.ST_MOTION_MOV_STATE>();

        public int LenMismatchCount;

        public void OnData(IntPtr data, int len)
        {
            try
            {
                if (data == IntPtr.Zero || len <= 0) { LenMismatchCount++; return; }
                var st = (Mp212.ST_MOTION_MOV_STATE)Marshal.PtrToStructure(data, typeof(Mp212.ST_MOTION_MOV_STATE));
                _queue.Enqueue(st);
            }
            catch
            {
                LenMismatchCount++;
            }
        }

        public bool TryDequeue(out Mp212.ST_MOTION_MOV_STATE st) => _queue.TryDequeue(out st);
    }
}
