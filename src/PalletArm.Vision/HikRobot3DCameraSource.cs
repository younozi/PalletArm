using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PalletArm.Core.Abstractions;

namespace PalletArm.Vision
{
    /// <summary>
    /// 海康机器人 3D 相机适配器【骨架】。
    /// 接入对象：MV-DP（如 MV-DP2150-01H）/ MV-DL（如 MV-DL2125-04H-R）系列 3D 相机。
    /// 注意：走海康官方 MVS / 3D 相机 SDK，与 MPSDK 无关（MPSDK 不提供视觉接口）。
    /// 接入步骤（真设备时只需改本项目这两个文件）：
    ///   1) 本文件：引用海康 3D 相机 SDK，在 CaptureAsync 内取深度图 → 点云 → 箱体检测；
    ///   2) config/vision.json：填 handEyeMatrix（相机→基坐标 4x4）与相机 IP。
    /// </summary>
    public sealed class HikRobot3DCameraSource : IVisionSource
    {
        public string Name => "HikRobot3DCamera";
        public bool IsAvailable => false; // 接入后改为设备在线判断

        public Task<IReadOnlyList<DetectedBox>> CaptureAsync(CancellationToken ct)
        {
            throw new NotImplementedException("海康 3D 相机适配器为预留骨架：接真设备时实现本方法（见类注释步骤）");
        }
    }

    /// <summary>
    /// Mech-Mind（梅卡曼德）相机适配器【骨架】。同样走其官方 SDK，与 MPSDK 无关。
    /// </summary>
    public sealed class MechEyeSource : IVisionSource
    {
        public string Name => "MechEye";
        public bool IsAvailable => false;

        public Task<IReadOnlyList<DetectedBox>> CaptureAsync(CancellationToken ct)
        {
            throw new NotImplementedException("MechEye 适配器为预留骨架：接真设备时实现本方法");
        }
    }
}
