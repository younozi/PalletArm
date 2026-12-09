namespace PalletArm.Core.Models
{
    /// <summary>箱子规格（视觉/传送带侧的输入，mm / kg）</summary>
    public sealed class BoxSpec
    {
        public double L, W, H;    // 未旋转原始尺寸 mm
        public double MassKg;     // 质量，负值表示未知
    }
}
