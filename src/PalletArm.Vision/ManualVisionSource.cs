using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Geometry;

namespace PalletArm.Vision
{
    /// <summary>
    /// 手动视觉源（假实现）：从 JSON 文件读箱子列表，用于无相机联调。
    /// 文件格式：
    /// {
    ///   "boxes": [
    ///     { "x": 400, "y": 0, "z": 100, "roll": 180, "pitch": 0, "yaw": 0,
    ///       "l": 500, "w": 400, "h": 300, "confidence": 1.0 }
    ///   ]
    /// }
    /// 坐标为基坐标系（mm/deg）。接真相机前用它把整条流程先跑通。
    /// </summary>
    public sealed class ManualVisionSource : IVisionSource
    {
        private readonly string _jsonPath;

        public ManualVisionSource(string jsonPath)
        {
            _jsonPath = jsonPath;
        }

        public string Name => "ManualVisionSource";
        public bool IsAvailable => File.Exists(_jsonPath);

        public Task<IReadOnlyList<DetectedBox>> CaptureAsync(CancellationToken ct)
        {
            return Task.Run<IReadOnlyList<DetectedBox>>(() =>
            {
                if (!File.Exists(_jsonPath))
                    throw new FileNotFoundException("手动视觉源 JSON 不存在: " + _jsonPath);

                var serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
                var raw = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(_jsonPath));
                var result = new List<DetectedBox>();
                if (raw != null && raw.TryGetValue("boxes", out var boxesObj) && boxesObj is System.Collections.IEnumerable boxes)
                {
                    foreach (var o in boxes)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        result.Add(new DetectedBox
                        {
                            Pose = new Pose(AsDouble(d, "x"), AsDouble(d, "y"), AsDouble(d, "z"),
                                            AsDouble(d, "roll"), AsDouble(d, "pitch"), AsDouble(d, "yaw")),
                            SizeLwh = new Vec3(AsDouble(d, "l"), AsDouble(d, "w"), AsDouble(d, "h")),
                            Confidence = d.ContainsKey("confidence") ? Convert.ToDouble(d["confidence"]) : 1.0
                        });
                    }
                }
                return (IReadOnlyList<DetectedBox>)result;
            }, ct);
        }

        private static double AsDouble(Dictionary<string, object> d, string key)
            => d.ContainsKey(key) ? Convert.ToDouble(d[key]) : 0.0;
    }
}
