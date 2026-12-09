using System;

namespace PalletArm.Core.Geometry
{
    /// <summary>
    /// 三维向量（mm）。仅承载尺寸/偏移，不含姿态。
    /// </summary>
    public sealed class Vec3
    {
        public double X, Y, Z;

        public Vec3() { }
        public Vec3(double x, double y, double z) { X = x; Y = y; Z = z; }

        public Vec3 Clone() => new Vec3(X, Y, Z);

        public double Length => Math.Sqrt(X * X + Y * Y + Z * Z);

        public override string ToString() => string.Format("({0:F2}, {1:F2}, {2:F2})", X, Y, Z);
    }

    /// <summary>
    /// 笛卡尔位姿。单位：位置 mm、角度 deg；姿态为 ZYX 欧拉角（先绕 Z(yaw)、再 Y(pitch)、再 X(roll)）。
    /// 与 SDK 的 ST_EULER / ST_HAR_EULER 字段一一对应：X↔dX, Y↔dY, Z↔dZ, Roll↔dRoll, Pitch↔dPitch, Yaw↔dYaw。
    /// Core 层统一 mm/deg，不做米制转换（陷阱 #3）。
    /// </summary>
    public sealed class Pose
    {
        public double X, Y, Z;
        public double Roll, Pitch, Yaw;

        public Pose() { }

        public Pose(double x, double y, double z, double roll, double pitch, double yaw)
        {
            X = x; Y = y; Z = z; Roll = roll; Pitch = pitch; Yaw = yaw;
        }

        public Pose Clone() => new Pose(X, Y, Z, Roll, Pitch, Yaw);

        /// <summary>仅抬升/平移 Z（安全高度用）</summary>
        public Pose WithZOffset(double dz) => new Pose(X, Y, Z + dz, Roll, Pitch, Yaw);

        /// <summary>欧氏距离（mm，姿态不参与）</summary>
        public double DistanceTo(Pose other)
        {
            double dx = X - other.X, dy = Y - other.Y, dz = Z - other.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }

        public override string ToString() =>
            string.Format("X={0:F2} Y={1:F2} Z={2:F2} R={3:F2} P={4:F2} W={5:F2}", X, Y, Z, Roll, Pitch, Yaw);
    }
}
