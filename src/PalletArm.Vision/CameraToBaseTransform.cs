using PalletArm.Core.Geometry;

namespace PalletArm.Vision
{
    /// <summary>
    /// 相机坐标系 → 机器人基坐标系变换。
    /// 手眼标定结果（4×4 齐次矩阵）必须存配置，绝不在代码里写死。
    /// 矩阵按行主序：[r00 r01 r02 tx; r10 r11 r12 ty; r20 r21 r22 tz; 0 0 0 1]。
    /// </summary>
    public sealed class CameraToBaseTransform
    {
        private readonly double[] _m = { 1,0,0,0,  0,1,0,0,  0,0,1,0,  0,0,0,1 };

        public CameraToBaseTransform() { }

        /// <summary>从 16 元素行主序矩阵构造（config/vision.json 的 handEyeMatrix）</summary>
        public CameraToBaseTransform(double[] rowMajor4x4)
        {
            if (rowMajor4x4 == null || rowMajor4x4.Length != 16)
                throw new System.ArgumentException("handEyeMatrix 必须是 16 元素（行主序 4x4）");
            System.Array.Copy(rowMajor4x4, _m, 16);
        }

        /// <summary>平移部分作用到箱中心（姿态旋转由各相机适配器内部完成，见各骨架类 TODO）</summary>
        public Pose Translate(Pose cameraFramePose)
        {
            double x = _m[0] * cameraFramePose.X + _m[1] * cameraFramePose.Y + _m[2] * cameraFramePose.Z + _m[3];
            double y = _m[4] * cameraFramePose.X + _m[5] * cameraFramePose.Y + _m[6] * cameraFramePose.Z + _m[7];
            double z = _m[8] * cameraFramePose.X + _m[9] * cameraFramePose.Y + _m[10] * cameraFramePose.Z + _m[11];
            return new Pose(x, y, z, cameraFramePose.Roll, cameraFramePose.Pitch, cameraFramePose.Yaw);
        }
    }
}
