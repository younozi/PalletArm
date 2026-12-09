using System;
using System.Collections.Generic;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Logging;
using PalletArm.Mpsdk.Interop;

namespace PalletArm.Mpsdk
{
    /// <summary>
    /// IIoService 的 MPSDK V2.1.2 实现。
    /// V2.1.2 与 V2.3 的 IO 寻址差异：V2.3 按信号名寻址（MP_SetConfigIOLevelStatus）；
    /// V2.1.2 按设备 Key 寻址（MP_SetIOLevelsByKey），名称 → Key 映射通过
    /// MP_GetConfigIOAttributeList 拉取组态后缓存。
    /// 路径百分比 IO 触发（MP_SetIOTriggerDuringMotion）V2.1.2 无对应接口 → 记警告并忽略。
    /// </summary>
    public sealed class MpsdkIoService : IIoService
    {
        private readonly MpsdkSession _session;
        private readonly ILog _log;
        private readonly object _attrLock = new object();
        private Dictionary<string, Mp212.ST_IO_ATTRIBUTE> _attrByName; // 信号名 → 组态属性（含 Key）

        public MpsdkIoService(MpsdkSession session, ILog log)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _log = log ?? throw new ArgumentNullException(nameof(log));
        }

        public bool ReadInput(string signalName)
        {
            int key = ResolveKey(signalName, isInput: true);
            long ret = 0;
            var list = new Mp212.ST_INT_LEVEL_INFO_LIST
            {
                nNum = 0,
                stLevelInfoList = new Mp212.ST_INT_LEVEL_INFO[16],
            };
            ret = _session.Call("MP_GetConfigIOIntegerLevelStateList", () =>
            {
                var query = new Mp212.ST_INT_LEVEL_QUERY
                {
                    nNum = 1,
                    stIntIOAttrList = new[]
                    {
                        new Mp212.ST_INT_IO_ATTR { szIOName = signalName, nKey = key, eType = Mp212.MP_IO_DI },
                    },
                };
                return Mp212.MP_GetConfigIOIntegerLevelStateList(_session.Handle, query, ref list);
            });
            if (ret != Mp212.MP_SUCCESS)
                throw new MpsdkException(string.Format("读 DI [{0}] 失败: 0x{1:X} {2}", signalName, ret, _session.TranslateError(ret)), ret);
            if (list.nNum < 1 || list.stLevelInfoList == null || list.stLevelInfoList.Length < 1)
                throw new MpsdkException(string.Format("读 DI [{0}] 失败：控制器未返回电平值", signalName), -1);
            return list.stLevelInfoList[0].nValue == 1;
        }

        public void WriteOutput(string signalName, bool onOff)
        {
            int key = ResolveKey(signalName, isInput: false);
            _session.Call("MP_SetIOLevelsByKey", () =>
            {
                var param = new Mp212.ST_IO_LEVEL_PARAM { nKey = key, eType = Mp212.E_IO_OUT_SIGNAL };
                return Mp212.MP_SetIOLevelsByKey(_session.Handle, param, onOff ? 1 : 0);
            });
        }

        /// <summary>
        /// 路径百分比 IO 触发：V2.1.2 无对应接口（V2.2.0+ 才有 MP_SetIOTriggerDuringMotion）。
        /// 码垛 Runner 当前不使用该方法（吸/放走 WriteOutput），此处记录警告并忽略。
        /// </summary>
        public void TriggerIoOnPath(int pathId, double percent, string signalName, bool value)
        {
            _log.Warn(string.Format(
                "TriggerIoOnPath(path={0}, {1}%, {2}={3}) 在 V2.1.2 不受支持，已忽略；请改用分段阻塞运动 + WriteOutput",
                pathId, percent, signalName, value ? "ON" : "OFF"));
        }

        /// <summary>枚举控制器 IO 组态中的 DI/DO 信号名（配置校验用）。</summary>
        public IReadOnlyList<string> ListSignalNames(bool isInput)
        {
            EnsureAttrCache();
            var result = new List<string>();
            lock (_attrLock)
            {
                int want = isInput ? Mp212.MP_IO_DI : Mp212.MP_IO_DO;
                foreach (var kv in _attrByName)
                    if (kv.Value.eType == want) result.Add(kv.Key);
            }
            result.Sort(StringComparer.OrdinalIgnoreCase);
            return result;
        }

        /// <summary>信号名 → 组态 Key（缓存 miss 时拉取一次全量组态）</summary>
        private int ResolveKey(string signalName, bool isInput)
        {
            EnsureAttrCache();
            lock (_attrLock)
            {
                Mp212.ST_IO_ATTRIBUTE attr;
                if (_attrByName.TryGetValue(signalName, out attr))
                    return attr.nKey;
            }
            // 失败时列出控制器组态里实际存在的信号名，方便现场核对 io.json
            int want = isInput ? Mp212.MP_IO_DI : Mp212.MP_IO_DO;
            var names = new List<string>();
            lock (_attrLock)
            {
                foreach (var kv in _attrByName)
                    if (kv.Value.eType == want) names.Add(kv.Key);
            }
            names.Sort(StringComparer.OrdinalIgnoreCase);
            string available = names.Count > 0 ? string.Join(", ", names.GetRange(0, Math.Min(20, names.Count))) : "（组态中没有任何 " + (isInput ? "DI" : "DO") + " 信号）";
            throw new MpsdkException(string.Format(
                "信号 [{0}] 不在控制器 IO 组态中（{1}）。组态中实际存在的{1}信号：{2}。请把 config\\io.json 里的名字改成其中之一。",
                signalName, isInput ? "DI" : "DO", available), -1);
        }

        /// <summary>拉取并缓存控制器 IO 组态（名称 → 属性/Key）。失败不缓存，下次重试。</summary>
        private void EnsureAttrCache()
        {
            lock (_attrLock)
            {
                if (_attrByName != null) return;
            }

            var list = new Mp212.ST_IO_ATTRIBUTE_LIST { nNum = 0, stIOAttrList = new Mp212.ST_IO_ATTRIBUTE[500] };
            long ret = _session.Call("MP_GetConfigIOAttributeList", () =>
                Mp212.MP_GetConfigIOAttributeList(_session.Handle, ref list));
            if (ret != Mp212.MP_SUCCESS)
                throw new MpsdkException(string.Format("拉取 IO 组态失败: 0x{0:X} {1}", ret, _session.TranslateError(ret)), ret);

            var map = new Dictionary<string, Mp212.ST_IO_ATTRIBUTE>(StringComparer.OrdinalIgnoreCase);
            int n = list.nNum;
            if (n > list.stIOAttrList.Length) n = list.stIOAttrList.Length;
            for (int i = 0; i < n; i++)
            {
                var a = list.stIOAttrList[i];
                _log.Info(string.Format("IO组态[{0}]: 名称=\"{1}\" Key={2} 类型={3}（0=DI 1=DO 2=GI 3=GO）",
                    i, a.szIOName, a.nKey, a.eType));
                if (!string.IsNullOrEmpty(a.szIOName) && !map.ContainsKey(a.szIOName))
                    map[a.szIOName] = a;
            }
            lock (_attrLock) _attrByName = map;
            _log.Info(string.Format("IO 组态缓存完成：{0} 个信号。config\\io.json 的信号名必须与上表名称完全一致", map.Count));
        }
    }
}
