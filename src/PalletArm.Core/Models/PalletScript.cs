using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace PalletArm.Core.Models
{
    /// <summary>剧本中的单件货物（GOPT 既有输出格式，字段含义见 PalletGrid 注释，不要改）</summary>
    public sealed class PalletItem
    {
        public int Index;             // 件序号（从 1 开始）
        public double L, W, H;        // 未旋转的原始长宽高（格数）
        public int X1, Y1, Z1;        // 占地格坐标 + 底面所在层
        public int Rot;               // 0/1，1 = 绕竖直轴转 90°

        /// <summary>可选：本件专用取料位姿 [x,y,z,roll,pitch,yaw]（mm/deg），覆盖 pallet.json 全局 pickPose。多取料点试跑用。</summary>
        public double[] PickPose;

        /// <summary>可选：本件专用放料位姿 [x,y,z,roll,pitch,yaw]（mm/deg），覆盖 basePose+格位推算。放料姿态与 basePose 不同时必填。</summary>
        public double[] PlacePose;
    }

    /// <summary>垛盘/集装箱轮廓（格数）</summary>
    public sealed class PalletContainer
    {
        public double L, W, H;
    }

    /// <summary>
    /// 码垛剧本：算法结果 JSON。示例：
    /// {
    ///   "name": "gopt_run_33",
    ///   "container": { "L": 10, "W": 10, "H": 10 },
    ///   "cellMm": 100,
    ///   "items": [ { "index": 1, "l": 5, "w": 4, "h": 5, "x1": 0, "y1": 0, "z1": 0, "rot": 1 } ]
    /// }
    /// </summary>
    public sealed class PalletScript
    {
        public string Name = "";
        public PalletContainer Container = new PalletContainer();
        public double CellMm = 100;
        public List<PalletItem> Items = new List<PalletItem>();

        /// <summary>可选：全部件完成后的收尾停靠位姿 [x,y,z,roll,pitch,yaw]（如回原点），MOVJ 前往。</summary>
        public double[] ParkPose;

        /// <summary>从 JSON 文件载入并做基本校验（异常携带可读信息）。</summary>
        public static PalletScript LoadFromJsonFile(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("剧本文件不存在: " + path);

            var json = File.ReadAllText(path);
            var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            PalletScript script;
            try
            {
                script = serializer.Deserialize<PalletScript>(json);
            }
            catch (ArgumentException ex)
            {
                throw new InvalidDataException("剧本 JSON 解析失败: " + ex.Message, ex);
            }

            if (script == null)
                throw new InvalidDataException("剧本 JSON 为空或格式不正确: " + path);
            script.Validate();
            return script;
        }

        public void Validate()
        {
            if (CellMm <= 0) throw new InvalidDataException("剧本 cellMm 必须为正数");
            if (Items == null || Items.Count == 0) throw new InvalidDataException("剧本 items 为空，没有可执行件");
            foreach (var it in Items)
            {
                if (it.L <= 0 || it.W <= 0 || it.H <= 0)
                    throw new InvalidDataException(string.Format(
                        "件 {0} 尺寸非法: l={1} w={2} h={3}", it.Index, it.L, it.W, it.H));
                if (it.Rot != 0 && it.Rot != 1)
                    throw new InvalidDataException(string.Format("件 {0} rot 只能为 0 或 1，实际 {1}", it.Index, it.Rot));
                if (it.X1 < 0 || it.Y1 < 0 || it.Z1 < 0)
                    throw new InvalidDataException(string.Format("件 {0} 格坐标为负: ({1},{2},{3})", it.Index, it.X1, it.Y1, it.Z1));
                if (it.PickPose != null && it.PickPose.Length != 6)
                    throw new InvalidDataException(string.Format("件 {0} pickPose 必须为 6 个元素 [x,y,z,roll,pitch,yaw]", it.Index));
                if (it.PlacePose != null && it.PlacePose.Length != 6)
                    throw new InvalidDataException(string.Format("件 {0} placePose 必须为 6 个元素 [x,y,z,roll,pitch,yaw]", it.Index));
            }
            if (ParkPose != null && ParkPose.Length != 6)
                throw new InvalidDataException("parkPose 必须为 6 个元素 [x,y,z,roll,pitch,yaw]");
        }
    }
}
