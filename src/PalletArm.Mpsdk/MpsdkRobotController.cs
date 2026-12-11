using System;
using System.Collections.Generic;
using System.Threading;
using PalletArm.Core.Abstractions;
using PalletArm.Core.Config;
using PalletArm.Core.Geometry;
using PalletArm.Core.Logging;
using PalletArm.Mpsdk.Interop;

namespace PalletArm.Mpsdk
{
    /// <summary>
    /// IRobotController 的 MPSDK V2.1.2 实现（唯一接触 SDK 的机器人通道）。
    /// 阻塞单段运动：MOVJ 用 MP_MovToPresetPoseWithJnt、MOVL 用 MP_MovToPresetPoseWithPose；
    /// 到位判定：下发 → 等 IN_ACTION（≤2s，超时做"已到点"复核）→ 等 ALREADY_STOP（超时 Stop+抛异常），见 SDK_NOTES §6。
    /// 状态只走订阅回调（陷阱 #7：禁止高频同步查询）。
    /// 连续队列（实时运动模式）：Enter → ChangeRunMode → Movl/MovjPosToMotionQueue → Start → 等 nStopFlag=1 → Exit。
    /// </summary>
    public sealed class MpsdkRobotController : IRobotController
    {
        private readonly MpsdkSession _session;
        private readonly RobotConfig _cfg;
        private readonly ILog _log;

        private readonly object _stateLock = new object();
        private RobotState _state = new RobotState();

        private readonly object _moveLock = new object();     // 串行化阻塞运动
        private Timer _pollTimer;                              // 消费回调队列 → RobotState → 事件
        private bool _firstStatusLogged;                       // 诊断：首帧状态 dump
        private Timer _statusDiagTimer;                        // 诊断：连接后 10s 检查状态推送是否到达

        // ---- 查询模式（状态推送不可用时的兜底通道） ----
        // 老固件控制器状态报文与 V2.1.2 SDK 不匹配时，订阅推送的数据恒为全 0（官方注释：
        // "解析状态数据失败未能完成数据更新"）。此时切换为主动查询：MP_GetRobotPose 每 300ms
        // 更新位姿，"运动中"用位姿变化判定，伺服灯用本地上电状态跟踪。
        private bool _pollFallback;                            // 是否已切换查询模式
        private int _zeroFrameCount;                           // 连续全 0 状态帧计数（≥10 触发切换）
        private Timer _queryTimer;                             // 查询模式周期查询
        private Pose _lastQueryPose;                           // 上次查询位姿（运动中判定）
        private bool _localServoOn;                            // 查询模式下伺服灯的本地跟踪（SetMotorOn/Off）
        private bool _localEStop;                              // 查询模式下急停灯的本地跟踪（程序侧急停/复位）
        private DateTime _lastQueryWarnTick = DateTime.MinValue; // 查询失败告警节流
        private bool _realTimeEntered;
        private bool _absSpeedWarned;                          // V2.1.2 队列不支持绝对速度，只警告一次

        // 点动状态：记录每个轴当前点动方向，停止时恢复
        private readonly int[] _jogDirs = new int[6];

        public bool IsConnected => _session.IsConnected;

        public RobotState State
        {
            get { lock (_stateLock) return _state.Clone(); }
        }

        public event EventHandler<RobotState> StateChanged;

        public MpsdkRobotController(MpsdkSession session, RobotConfig cfg, ILog log)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _cfg = cfg ?? throw new ArgumentNullException(nameof(cfg));
            _log = log ?? throw new ArgumentNullException(nameof(log));

            // 100ms 消费周期：状态订阅 1000ms，这里更快只为降低 UI 延迟
            _pollTimer = new Timer(DrainCallbacks, null, 200, 100);
        }

        // ---------------- 连接 ----------------

        public void Connect()
        {
            _session.Connect();
            _session.Call("MP_SetSpeedPercent", () =>
                Mp212.MP_SetSpeedPercent(_session.Handle, _cfg.DefaultSpeedPercent));

            // 诊断：10 秒后仍未收到任何机器人状态推送则告警（区分"没推送"与"推送全 0"）；
            // 同时主动查询一次位姿——老固件（如 V2.0.0.2）状态推送可能全 0，同步查询是备选通道
            _statusDiagTimer = new Timer(o =>
            {
                try
                {
                    if (_session.StatusCallback.ReceivedCount == 0)
                        _log.Warn("【诊断】连接已 10 秒，但未收到任何机器人状态推送（ReceivedCount=0）——请把本日志发开发");
                    else
                        _log.Info(string.Format("【诊断】状态推送正常：收到 {0} 帧，最后帧长度={1}（预期 584），解析失败 {2} 次",
                            _session.StatusCallback.ReceivedCount, _session.StatusCallback.LastLen, _session.StatusCallback.LenMismatchCount));

                    // 主动查询位姿（基坐标系 csType=1）
                    var cs = new Mp212.ST_CS_INFO { nCsType = 1, nCsID = 0, nToolID = 0 };
                    var pose = new Mp212.HRC_POSE();
                    long ret = _session.Call("MP_GetRobotPose", () =>
                        Mp212.MP_GetRobotPose(_session.Handle, cs, ref pose));
                    if (ret == Mp212.MP_SUCCESS)
                        _log.Info(string.Format("【诊断】MP_GetRobotPose 同步查询成功: x={0} y={1} z={2} roll={3} pitch={4} yaw={5}",
                            pose.pose.x, pose.pose.y, pose.pose.z, pose.pose.roll, pose.pose.pitch, pose.pose.yaw));
                    else
                        _log.Warn(string.Format("【诊断】MP_GetRobotPose 同步查询失败: 0x{0:X} {1}", ret, _session.TranslateError(ret)));
                }
                catch (Exception ex) { _log.Warn("【诊断】异常: " + ex.Message); }
            }, null, 10000, Timeout.Infinite);
        }

        public void Disconnect()
        {
            try { ExitRealTimeIfNeeded(); } catch { /* 收尾尽力 */ }
            _session.Disconnect();
        }

        // ---------------- 伺服/报警/停止 ----------------

        public void EnableServo()
        {
            // 前置：已取得控制权 + 示教员及以上（MpsdkSession.Connect 已保证）
            long ret = _session.Call("MP_SetMotorOn", () => Mp212.MP_SetMotorOn(_session.Handle));
            if (ret == Mp212.MP_SUCCESS) _localServoOn = true;   // 查询模式下伺服灯靠本地跟踪
        }

        public void DisableServo()
        {
            long ret = _session.Call("MP_SetMotorOff", () => Mp212.MP_SetMotorOff(_session.Handle));
            if (ret == Mp212.MP_SUCCESS) _localServoOn = false;
        }

        public void ResetAlarms()
        {
            long ret = _session.Call("MP_EliminateAllAlarm", () => Mp212.MP_EliminateAllAlarm(_session.Handle));
            if (ret == Mp212.MP_SUCCESS) _localEStop = false;    // 消警同时复位本地急停灯
        }

        /// <summary>
        /// 立即停（急停按钮）。V2.1.2 头文件明确 MP_StopPlanTrajectory"不保证机械臂处于停止状态"且 V2.3 文档注明适用于手动模式，
        /// 对自动模式的预设点运动可能无效（2026-12-11 真机事故验证）。停机链按序升级：
        /// 实时队列 → MP_StopRobotMotion(官方统一停止接口) → MP_StopPlanTrajectory → MP_SetEmergencyStop(软急停,固件≥2.1.100,老固件可能不支持)，
        /// 再用位姿查询验证确实停住；仍在移动则伺服下电兜底（物理级保证）。任何一级失败都继续下一级。
        /// </summary>
        public void Stop()
        {
            if (_realTimeEntered)
            {
                TryStopStep("MP_StopExecuteMotionQueue(实时队列)", () => Mp212.MP_StopExecuteMotionQueue(_session.Handle));
            }
            TryStopStep("MP_StopRobotMotion(统一停止)", () => Mp212.MP_StopRobotMotion(_session.Handle));
            TryStopStep("MP_StopPlanTrajectory(规划停止)", () => Mp212.MP_StopPlanTrajectory(_session.Handle));
            TryStopStep("MP_SetEmergencyStop(软急停)", () => Mp212.MP_SetEmergencyStop(_session.Handle, 1));

            if (!VerifyStoppedWithin(600))
            {
                _log.Error("【急停】停机指令下发 600ms 后仍在移动 → 伺服下电兜底");
                try
                {
                    _session.Call("MP_SetMotorOff", () => Mp212.MP_SetMotorOff(_session.Handle));
                }
                catch (Exception ex) { _log.Error("【急停】伺服下电失败: " + ex.Message); }
            }

            _localEStop = true;                                  // 查询模式下急停灯本地点亮
            _localServoOn = false;                               // 停机后伺服视为掉电，需重新上电
            _log.Warn("【急停】停机链执行完毕（统一停止→规划停止→软急停→验证/下电兜底）");
        }

        private void TryStopStep(string name, Func<long> call)
        {
            try
            {
                long ret = _session.Call(name, call);
                if (ret != Mp212.MP_SUCCESS)
                    _log.Warn(string.Format("【急停】{0} 返回 0x{1:X}（继续下一级）", name, ret));
            }
            catch (Exception ex) { _log.Warn("【急停】" + name + " 异常: " + ex.Message); }
        }

        /// <summary>急停后验证：totalMs 内 TCP 位移收敛到 &lt;0.5mm 视为已停。查询失败/异常时返回 true（上一级已尽力，不阻塞停机链）。</summary>
        private bool VerifyStoppedWithin(int totalMs)
        {
            try
            {
                var p0 = QueryPoseXYZ();
                if (p0 == null) return true;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < totalMs)
                {
                    System.Threading.Thread.Sleep(120);
                    var p1 = QueryPoseXYZ();
                    if (p1 == null) return true;
                    double dx = p1.Item1 - p0.Item1;
                    double dy = p1.Item2 - p0.Item2;
                    double dz = p1.Item3 - p0.Item3;
                    if (Math.Sqrt(dx * dx + dy * dy + dz * dz) < 0.5) return true;
                    p0 = p1;
                }
                return false;
            }
            catch { return true; }
        }

        /// <summary>同步查询 TCP (x,y,z)，失败返回 null。csType=1 基坐标系。</summary>
        private Tuple<double, double, double> QueryPoseXYZ()
        {
            var cs = new Mp212.ST_CS_INFO { nCsType = 1, nCsID = 0, nToolID = 0 };
            var pose = new Mp212.HRC_POSE();
            long ret = _session.Call("MP_GetRobotPose", () => Mp212.MP_GetRobotPose(_session.Handle, cs, ref pose));
            if (ret != Mp212.MP_SUCCESS) return null;
            return Tuple.Create(pose.pose.x, pose.pose.y, pose.pose.z);
        }

        /// <summary>急停复位（查询模式下熄灭本地急停灯）。</summary>
        public void ResetEStop()
        {
            _localEStop = false;
        }

        public void SetSpeedPercent(int percent)
        {
            if (percent < 1 || percent > 100) throw new ArgumentOutOfRangeException(nameof(percent), "速度百分比 1..100");
            _session.Call("MP_SetSpeedPercent", () => Mp212.MP_SetSpeedPercent(_session.Handle, percent));
        }

        // ---------------- 软限位（关节软极限 + 空间软限位） ----------------

        public SoftLimits GetSoftLimits()
        {
            var raw = NewSoftLimitRaw();
            _session.Call("MP_GetAxleSoftLimit", () => Mp212.MP_GetAxleSoftLimit(_session.Handle, ref raw));
            return FromRaw(raw);
        }

        public void SetSoftLimits(SoftLimits limits)
        {
            if (limits == null) throw new ArgumentNullException(nameof(limits));
            if (!IsConnected) throw new InvalidOperationException("未连接控制器");
            for (int i = 0; i < 6; i++)
                if (limits.JntMin[i] >= limits.JntMax[i] || limits.SpaceMin[i] >= limits.SpaceMax[i])
                    throw new ArgumentException(string.Format("软限位第 {0} 轴/分量 min >= max", i + 1));

            var raw = NewSoftLimitRaw();
            ToRaw(limits, ref raw);
            _session.Call("MP_SetAxleSoftLimit", () => Mp212.MP_SetAxleSoftLimit(_session.Handle, ref raw));

            // 安全参数写入必须回读校验：不一致立即报错，防止"以为设了其实没设"
            var back = NewSoftLimitRaw();
            _session.Call("MP_GetAxleSoftLimit", () => Mp212.MP_GetAxleSoftLimit(_session.Handle, ref back));
            const double eps = 1e-6;
            for (int i = 0; i < 6; i++)
            {
                if (Math.Abs(back.stJntAxisSoftLimit[i].dValidMinValue - limits.JntMin[i]) > eps ||
                    Math.Abs(back.stJntAxisSoftLimit[i].dValidMaxValue - limits.JntMax[i]) > eps ||
                    Math.Abs(back.stSpaceSoftLimit[i].dValidMinValue - limits.SpaceMin[i]) > eps ||
                    Math.Abs(back.stSpaceSoftLimit[i].dValidMaxValue - limits.SpaceMax[i]) > eps)
                    throw new InvalidOperationException(
                        string.Format("软限位回读不一致（第 {0} 轴/分量），请到示教器「安全设定」人工核对", i + 1));
            }
        }

        private static Mp212.ST_SOFT_LIMIT NewSoftLimitRaw()
        {
            return new Mp212.ST_SOFT_LIMIT
            {
                stJntAxisSoftLimit = new Mp212.ST_UNIT_DOUBLE_RANGE[7],
                stSpaceSoftLimit = new Mp212.ST_UNIT_DOUBLE_RANGE[6]
            };
        }

        private static SoftLimits FromRaw(Mp212.ST_SOFT_LIMIT r)
        {
            var s = new SoftLimits();
            for (int i = 0; i < 6; i++)
            {
                s.JntMin[i] = r.stJntAxisSoftLimit[i].dValidMinValue;
                s.JntMax[i] = r.stJntAxisSoftLimit[i].dValidMaxValue;
                s.SpaceMin[i] = r.stSpaceSoftLimit[i].dValidMinValue;
                s.SpaceMax[i] = r.stSpaceSoftLimit[i].dValidMaxValue;
            }
            return s;
        }

        private static void ToRaw(SoftLimits s, ref Mp212.ST_SOFT_LIMIT r)
        {
            for (int i = 0; i < 6; i++)
            {
                r.stJntAxisSoftLimit[i].dValidMinValue = s.JntMin[i];
                r.stJntAxisSoftLimit[i].dValidMaxValue = s.JntMax[i];
                r.stSpaceSoftLimit[i].dValidMinValue = s.SpaceMin[i];
                r.stSpaceSoftLimit[i].dValidMaxValue = s.SpaceMax[i];
            }
        }

        // ---------------- 阻塞式单段运动 ----------------

        public void MoveTo(Pose target, RobotMotionType type, double linearSpeedMmS = 0,
                           int blendRadiusMm = 0, int timeoutMs = 30000)
        {
            if (!IsConnected) throw new InvalidOperationException("未连接控制器");
            lock (_moveLock)
            {
                WaitIdle(5000);

                if (type == RobotMotionType.Linear)
                {
                    IssueLinearMove(target);
                }
                else
                {
                    // MOVJ：位姿 → 关节角（用当前构型保证逆解唯一），再走 WithJnt
                    var jnt = PoseToJoints(target);
                    IssueJointMove(jnt);
                }

                WaitStartedAndStopped(target, timeoutMs);
            }
        }

        public void MoveJoints(double[] jointsDeg, int timeoutMs = 30000)
        {
            if (!IsConnected) throw new InvalidOperationException("未连接控制器");
            if (jointsDeg == null || jointsDeg.Length == 0) throw new ArgumentException("关节角为空");
            lock (_moveLock)
            {
                WaitIdle(5000);
                IssueJointMove(jointsDeg);
                // 关节运动也用笛卡尔目标参与到位判定（否则"已在目标点"时无依据、误报超时）
                WaitStartedAndStopped(JointsToTargetPose(jointsDeg), timeoutMs);
            }
        }

        /// <summary>关节角 → 笛卡尔位姿（用于关节运动的到位判定）；失败返回 null 退回稳定兜底</summary>
        private Pose JointsToTargetPose(double[] jointsDeg)
        {
            try
            {
                var jnt = new double[Mp212.HRC_AXIS_NUM_MAX];
                for (int i = 0; i < jointsDeg.Length && i < Mp212.HRC_AXIS_NUM_MAX; i++) jnt[i] = jointsDeg[i];
                var hj = new Mp212.HRC_JNT
                {
                    jnt = jnt,
                    csSelect = new Mp212.HRC_CS_SELECT { csType = Mp212.CS_TYPE_BASE, csID = 0 },
                    toolID = 0,
                    exjnt = new double[Mp212.HRC_EAXIS_NUM_MAX],
                    exFlg = 0,
                };
                var hp = new Mp212.HRC_POSE();
                long ret = _session.Call("MP_ConvertJntToPose", () =>
                    Mp212.MP_ConvertJntToPose(_session.Handle, ref hj, ref hp));
                if (ret != Mp212.MP_SUCCESS)
                {
                    _log.Warn("MP_ConvertJntToPose 失败: 0x" + ret.ToString("X") + "，到位判定退回稳定兜底");
                    return null;
                }
                return new Pose(hp.pose.x, hp.pose.y, hp.pose.z, hp.pose.roll, hp.pose.pitch, hp.pose.yaw);
            }
            catch (Exception ex)
            {
                _log.Warn("关节→位姿换算异常: " + ex.Message);
                return null;
            }
        }

        /// <summary>
        /// 下发单段 MOVL（直线插补）。csType=1（基坐标系，陷阱 #1）；cfg 用当前构型回填（陷阱 #2）。
        /// </summary>
        private void IssueLinearMove(Pose target)
        {
            int[] cfg = ReadCurrentConfig();
            long ret = _session.Call("MP_MovToPresetPoseWithPose", () =>
            {
                var pose = BuildHrcPose(target, cfg);
                return Mp212.MP_MovToPresetPoseWithPose(_session.Handle, ref pose);
            });
            if (ret != Mp212.MP_SUCCESS)
                throw new MpsdkException(string.Format("MOVL 下发被控制器拒绝: 0x{0:X} {1}（目标 {2}）", ret, _session.TranslateError(ret), target), ret);
        }

        /// <summary>下发单段 MOVJ（关节角目标）。</summary>
        private void IssueJointMove(double[] jointsDeg)
        {
            long ret = _session.Call("MP_MovToPresetPoseWithJnt", () =>
            {
                var jnt = BuildHrcJnt(jointsDeg);
                return Mp212.MP_MovToPresetPoseWithJnt(_session.Handle, ref jnt);
            });
            if (ret != Mp212.MP_SUCCESS)
                throw new MpsdkException(string.Format("MOVJ 下发被控制器拒绝: 0x{0:X} {1}", ret, _session.TranslateError(ret)), ret);
        }

        /// <summary>
        /// 位姿 → 关节角（MP_ConvertPoseToJnt）。
        /// 大范围转移（如取料→放料）时当前构型提示下可能无解：依次回退 全零构型 → 镜像/单分量镜像构型。
        /// 全部失败则抛异常——绝不能把未初始化的关节角发给机器人（现场教训：曾导致手臂向全零位姿甩动）。
        /// </summary>
        private double[] PoseToJoints(Pose target)
        {
            int[] cur = ReadCurrentConfig();
            var candidates = new List<int[]> { cur, new[] { 0, 0, 0 } };
            candidates.Add(new[] { -cur[0], -cur[1], -cur[2] });
            candidates.Add(new[] { -cur[0], cur[1], cur[2] });
            candidates.Add(new[] { cur[0], -cur[1], cur[2] });
            candidates.Add(new[] { cur[0], cur[1], -cur[2] });

            long lastRet = 0; string lastErr = null;
            foreach (var cfg in candidates)
            {
                Mp212.HRC_JNT jnt = new Mp212.HRC_JNT();
                long ret = _session.Call("MP_ConvertPoseToJnt", () =>
                {
                    var pose = BuildHrcPose(target, cfg);
                    jnt = BuildHrcJnt(new double[Mp212.HRC_AXIS_NUM_MAX]);
                    return Mp212.MP_ConvertPoseToJnt(_session.Handle, ref pose, ref jnt);
                }, quiet: true);
                if (ret == Mp212.MP_SUCCESS)
                {
                    if (!ReferenceEquals(cfg, cur))
                        _log.Info(string.Format("位姿→关节角：当前构型 [{0}] 无解，改用构型 [{1}] 成功（J1={2:F1} J2={3:F1} J3={4:F1}）",
                            string.Join(",", cur), string.Join(",", cfg), jnt.jnt[0], jnt.jnt[1], jnt.jnt[2]));
                    var result = new double[6];
                    for (int i = 0; i < 6 && i < Mp212.HRC_AXIS_NUM_MAX; i++) result[i] = jnt.jnt[i];
                    return result;
                }
                lastRet = ret;
                lastErr = _session.TranslateError(ret);
            }
            throw new MpsdkException(string.Format(
                "位姿→关节角转换失败（已尝试当前构型/全零/镜像构型，最后错误 0x{0:X} {1}）。目标 {2} 可能不可达，任务中止。",
                lastRet, lastErr, target), lastRet);
        }

        /// <summary>读当前构型 cfg[3]（陷阱 #2：留 0 会逆解不唯一、手臂大幅翻转）。</summary>
        private int[] ReadCurrentConfig()
        {
            Mp212.HRC_POSE pose = new Mp212.HRC_POSE();
            _session.Call("MP_GetRobotPose", () =>
            {
                var cs = new Mp212.ST_CS_INFO { nCsType = Mp212.CS_TYPE_BASE, nCsID = 0, nToolID = 0 }; // 只支持基/世/工/用/外
                pose = BuildHrcPose(new Pose(0, 0, 0, 0, 0, 0), new int[3]);
                return Mp212.MP_GetRobotPose(_session.Handle, cs, ref pose);
            });
            return new[] { pose.cfg[0], pose.cfg[1], pose.cfg[2] };
        }

        private static Mp212.HRC_POSE BuildHrcPose(Pose p, int[] cfg)
        {
            return new Mp212.HRC_POSE
            {
                pose = new Mp212.HRC_EULER { x = p.X, y = p.Y, z = p.Z, roll = p.Roll, pitch = p.Pitch, yaw = p.Yaw },
                cfg = new int[3] { cfg != null && cfg.Length > 0 ? cfg[0] : 0,
                                   cfg != null && cfg.Length > 1 ? cfg[1] : 0,
                                   cfg != null && cfg.Length > 2 ? cfg[2] : 0 },
                turn = 0,                                   // 6 轴最小角度
                csSelect = new Mp212.HRC_CS_SELECT { csType = Mp212.CS_TYPE_BASE, csID = 0 },
                toolID = 0,
                exjnt = new double[Mp212.HRC_EAXIS_NUM_MAX],
                exFlg = 0,
            };
        }

        private static Mp212.HRC_JNT BuildHrcJnt(double[] jointsDeg)
        {
            var jnt = new double[Mp212.HRC_AXIS_NUM_MAX];
            for (int i = 0; i < jointsDeg.Length && i < Mp212.HRC_AXIS_NUM_MAX; i++) jnt[i] = jointsDeg[i];
            return new Mp212.HRC_JNT
            {
                jnt = jnt,
                csSelect = new Mp212.HRC_CS_SELECT { csType = Mp212.CS_TYPE_JNT, csID = 0 },  // 关节目标用关节坐标系
                toolID = 0,
                exjnt = new double[Mp212.HRC_EAXIS_NUM_MAX],
                exFlg = 0,
            };
        }

        /// <summary>
        /// 到位判定（SDK_NOTES §6）：等 IN_ACTION（≤2s）→ 等 ALREADY_STOP。
        /// 短行程可能在订阅周期内完成：IN_ACTION 超时后复核（MotionPercent≥99.9 或位姿误差≤容差）则视为已完成。
        /// </summary>
        private void WaitStartedAndStopped(Pose target, int timeoutMs)
        {
            // 查询模式：状态推送不可用，改用位姿查询到位判定
            if (_pollFallback)
            {
                WaitDoneByQuery(target, timeoutMs);
                return;
            }

            // 阶段 1：等运动启动
            var startDeadline = Environment.TickCount + _cfg.MotionStartWindowMs;
            bool started = false;
            while (Environment.TickCount < startDeadline)
            {
                var st = State;
                if (st.Moving) { started = true; break; }
                Thread.Sleep(50);
            }

            if (!started)
            {
                // 复核：可能已瞬间完成（极短行程 / 订阅周期 1000ms 之间错过）
                var st = State;
                bool reached = st.MotionPercent >= 99.9
                               || (target != null && st.CurrentPose.DistanceTo(target) <= _cfg.PoseToleranceMm);
                if (reached) return;
                throw new TimeoutException("运动指令下发后 " + _cfg.MotionStartWindowMs + "ms 内未启动（eMovStatus 未进入 IN_ACTION）");
            }

            // 阶段 2：等停止
            var stopDeadline = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < stopDeadline)
            {
                if (!State.Moving) return;
                Thread.Sleep(50);
            }

            Stop(); // 卡死兜底：先停再说
            throw new TimeoutException("运动超过 " + timeoutMs + "ms 仍未停止，已执行立即停止");
        }

        private void WaitIdle(int timeoutMs)
        {
            var deadline = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < deadline)
            {
                if (!State.Moving) return;
                Thread.Sleep(50);
            }
            throw new TimeoutException("等待机器人空闲超时（上一段运动未停止）");
        }

        // ---------------- 实时运动队列（码垛连续轨迹，SDK_NOTES §7；V2.1.2 三段式） ----------------

        public void EnqueueLinear(Pose target, double linearSpeedMmS, int blendRadiusMm)
        {
            if (linearSpeedMmS > 0 && !_absSpeedWarned)
            {
                _absSpeedWarned = true;
                _log.Warn("V2.1.2 实时运动队列不支持绝对笛卡尔速度(mm/s)，已回退为工程设置速度百分比");
            }
            EnsureRealTimeEntered();
            int pathId = NextPathId();
            _session.Call("MP_MovlPosToMotionQueue", () =>
            {
                var list = BuildMovlList(pathId, target, blendRadiusMm);
                return Mp212.MP_MovlPosToMotionQueue(_session.Handle, ref list);
            });
        }

        public void EnqueueJoint(double[] jointsDeg, int blendRadiusMm)
        {
            EnsureRealTimeEntered();
            int pathId = NextPathId();
            _session.Call("MP_MovjPosToMotionQueue", () =>
            {
                var list = BuildMovjList(pathId, jointsDeg, blendRadiusMm);
                return Mp212.MP_MovjPosToMotionQueue(_session.Handle, ref list);
            });
        }

        private static Mp212.ST_MOTION_MOVL_PARAM_LIST BuildMovlList(int pathId, Pose target, int blendRadiusMm)
        {
            var param = new Mp212.ST_MOTION_MOV_PARAM
            {
                nPathID = pathId,
                stMotionTarget = new Mp212.ST_MOTION_TARGET_INFO
                {
                    nTargetId = pathId,
                    nAccelerationPercent = 0,               // 0 = 不生效
                    ePosType = Mp212.MP_TARGET_POSE_EULER,
                    arrTargetPos = new double[Mp212.ROBOT_MAX_AXIS_NUM],
                },
                stMotionParam = new Mp212.ST_MOTION_PARAM_INFO
                {
                    nSpeedPercent = 0,                      // 0 = 按工程设置速度
                    nBlendRadius = blendRadiusMm,           // SDK 注释 0-10
                    nToolId = 0,
                    stCsSelect = new Mp212.HRC_CS_SELECT { csType = Mp212.CS_TYPE_BASE, csID = 0 },  // 基坐标系
                    nWorkPieceId = -1,
                    szRes = new int[4],
                },
            };
            param.stMotionTarget.arrTargetPos[0] = target.X;
            param.stMotionTarget.arrTargetPos[1] = target.Y;
            param.stMotionTarget.arrTargetPos[2] = target.Z;
            param.stMotionTarget.arrTargetPos[3] = target.Roll;
            param.stMotionTarget.arrTargetPos[4] = target.Pitch;
            param.stMotionTarget.arrTargetPos[5] = target.Yaw;

            return new Mp212.ST_MOTION_MOVL_PARAM_LIST
            {
                nTargetNum = 1,
                stMotionMovParam = new[] { param },
            };
        }

        private static Mp212.ST_MOTION_MOVJ_PARAM_LIST BuildMovjList(int pathId, double[] jointsDeg, int blendRadiusMm)
        {
            var param = new Mp212.ST_MOTION_MOV_PARAM
            {
                nPathID = pathId,
                stMotionTarget = new Mp212.ST_MOTION_TARGET_INFO
                {
                    nTargetId = pathId,
                    nAccelerationPercent = 0,
                    ePosType = Mp212.MP_TARGET_POSE_JNT,
                    arrTargetPos = new double[Mp212.ROBOT_MAX_AXIS_NUM],
                },
                stMotionParam = new Mp212.ST_MOTION_PARAM_INFO
                {
                    nSpeedPercent = 0,
                    nBlendRadius = blendRadiusMm,
                    nToolId = 0,
                    stCsSelect = new Mp212.HRC_CS_SELECT { csType = Mp212.CS_TYPE_JNT, csID = 0 },   // 关节目标
                    nWorkPieceId = -1,
                    szRes = new int[4],
                },
            };
            for (int i = 0; i < jointsDeg.Length && i < 6; i++)
                param.stMotionTarget.arrTargetPos[i] = jointsDeg[i];

            return new Mp212.ST_MOTION_MOVJ_PARAM_LIST
            {
                nTargetNum = 1,
                stMotionMovParam = new[] { param },
            };
        }

        public void StartQueuedMotion()
        {
            EnsureRealTimeEntered();
            _session.Call("MP_StartExecuteMotionQueue", () => Mp212.MP_StartExecuteMotionQueue(_session.Handle));
        }

        public void ClearQueue()
        {
            if (_realTimeEntered)
                _session.Call("MP_ClearMotionQueue", () => Mp212.MP_ClearMotionQueue(_session.Handle));
        }

        /// <summary>
        /// 阻塞等待队列运动停止。优先依据运动回调 nStopFlag=1；
        /// 回调未到但状态已停止（eMovStatus=ALREADY_STOP）时兜底放行。
        /// </summary>
        public bool WaitQueuedMotionDone(int timeoutMs)
        {
            var deadline = Environment.TickCount + timeoutMs;
            while (Environment.TickCount < deadline)
            {
                Mp212.ST_MOTION_MOV_STATE st;
                while (_session.MotionStateHandler.TryDequeue(out st))
                {
                    if (st.nStopFlag == 1) return true;
                }
                // 兜底：状态订阅显示已停止且 500ms 内无运动回调 → 视为完成
                if (!State.Moving)
                {
                    Thread.Sleep(300);
                    bool moreMotion;
                    Mp212.ST_MOTION_MOV_STATE s2;
                    moreMotion = _session.MotionStateHandler.TryDequeue(out s2);
                    if (!moreMotion || s2.nStopFlag == 1) return true;
                }
                Thread.Sleep(50);
            }
            return false;
        }

        private int _nextPathId = 1;
        private int NextPathId() => _nextPathId++;   // 从 1 递增

        private void EnsureRealTimeEntered()
        {
            if (_realTimeEntered) return;
            _session.Call("MP_EnterRealTimeMotionMode", () => Mp212.MP_EnterRealTimeMotionMode(_session.Handle));
            _session.Call("MP_ChangeRunMode", () =>
                Mp212.MP_ChangeRunMode(_session.Handle, Mp212.E_MOTION_HIGH_PRECISION_MODE));
            _session.Call("MP_ClearMotionQueue", () => Mp212.MP_ClearMotionQueue(_session.Handle));
            _realTimeEntered = true;
        }

        private void ExitRealTimeIfNeeded()
        {
            if (!_realTimeEntered) return;
            try
            {
                _session.Call("MP_StopExecuteMotionQueue", () => Mp212.MP_StopExecuteMotionQueue(_session.Handle));
                _session.Call("MP_ExitRealTimeMotionMode", () => Mp212.MP_ExitRealTimeMotionMode(_session.Handle));
            }
            finally { _realTimeEntered = false; }
        }

        // ---------------- 工具 / 工件坐标系 ----------------

        public void SetTool(int toolId)
        {
            // V2.1.2 通过运动参数/位姿结构体携带 toolID；全局激活工具接口不在本层依赖范围。
            // 保留接口语义：记录日志，实际工具随每次运动指令的 nToolId 字段生效。
            _log.Info(string.Format("SetTool({0})：V2.1.2 工具ID随运动指令携带（stMotionParam.nToolId / HRC_POSE.toolID）", toolId));
        }

        public void SetBase(int userFrameId)
        {
            // V2.1.2 坐标系随 csSelect（csType=USER, csID）携带；全局切换接口不在本层依赖范围。
            if (userFrameId < 0) return;
            _log.Info(string.Format("SetBase({0})：V2.1.2 用户坐标系随 csSelect 携带（csType={1}）", userFrameId, Mp212.CS_TYPE_USER));
        }

        // ---------------- 点动（UI 手动面板用；不在 IRobotController 接口内） ----------------

        /// <summary>单轴点动：positive=true 正向，false 负向。前置：上电 + 无报警。</summary>
        public void JogAxis(int axisIndex, bool positive)
        {
            if (axisIndex < 0 || axisIndex > 5) throw new ArgumentOutOfRangeException(nameof(axisIndex));
            for (int i = 0; i < 6; i++) _jogDirs[i] = Mp212.MP_JOG_DIR_STOP;
            _jogDirs[axisIndex] = positive ? Mp212.MP_JOG_DIR_POSITIVE : Mp212.MP_JOG_DIR_NEGATIVE;
            SendJog();
        }

        /// <summary>停止指定轴点动（全部停更安全）</summary>
        public void JogStopAll()
        {
            for (int i = 0; i < 6; i++) _jogDirs[i] = Mp212.MP_JOG_DIR_STOP;
            SendJog();
        }

        private void SendJog()
        {
            _session.Call("MP_SetJogMotion", () =>
            {
                var dir = new Mp212.ST_AXIS_DIR { nAxisNum = 6, szAxisDir = (int[])_jogDirs.Clone() };
                return Mp212.MP_SetJogMotion(_session.Handle, ref dir);
            });
        }

        // ---------------- 状态消费 ----------------

        /// <summary>定时消费回调队列（非 UI 线程），更新 RobotState 并触发事件。</summary>
        private void DrainCallbacks(object state)
        {
            try
            {
                bool changed = false;
                Mp212.ST_ROBOT_STATUS latest;
                bool has = false;

                while (_session.StatusCallback.TryDequeue(out latest))
                {
                    has = true;
                    changed = true;
                }

                if (has && !_pollFallback)
                {
                    // 检测连续全 0 帧（老固件状态报文解析失败）→ 自动切换查询模式
                    bool allZero = latest.eServoState == 0 && latest.eMovStatus == 0
                                   && latest.jnt_num == 0 && latest.uUpdateTime == 0;
                    _zeroFrameCount = allZero ? _zeroFrameCount + 1 : 0;
                    if (_zeroFrameCount >= 3)   // 3 帧全 0 即切换（真推送至少 uUpdateTime 非零，无误判风险）
                    {
                        _pollFallback = true;
                        _log.Info("状态推送连续 3 帧全 0（控制器状态报文解析失败），已切换为【主动查询模式】：位姿每 300ms 查询、运动中按位姿变化判定、伺服灯按本地上电状态显示");
                        lock (_stateLock) { _state.JointDeg = new double[0]; changed = true; }  // 查询模式无关节角数据源
                        if (_queryTimer == null)
                            _queryTimer = new Timer(QueryTick, null, 200, 300);
                    }
                }

                if (has)
                {
                    if (!_firstStatusLogged)
                    {
                        _firstStatusLogged = true;
                        _log.Info(string.Format(
                            "首帧机器人状态: len={0} servo={1} mov={2} 急停={3} jnt_num={4} percent={5} uUpdateTime={6} J=[{7}] pose=[x{8} y{9} z{10} r{11} p{12} w{13}]",
                            _session.StatusCallback.LastLen, latest.eServoState, latest.eMovStatus, latest.emergency_stat,
                            latest.jnt_num, latest.dCurMotionExecutionPercent, latest.uUpdateTime,
                            string.Join(",", latest.jnt ?? new double[0]),
                            latest.base_pose.x, latest.base_pose.y, latest.base_pose.z,
                            latest.base_pose.roll, latest.base_pose.pitch, latest.base_pose.yaw));
                    }
                    // 查询模式下订阅帧全是 0，跳过状态覆盖（查询线程负责 CurrentPose/Moving/ServoOn）
                    if (!_pollFallback)
                    {
                        lock (_stateLock)
                        {
                            var s = _state;
                            s.ServoOn = latest.eServoState == Mp212.MP_MOTOR_STATE_ENABLE;
                            s.Moving = latest.eMovStatus == Mp212.MP_MOV_STATUS_IN_ACTION
                                    || latest.eMovStatus == Mp212.MP_MOV_IN_STOP_PROCESS;
                            s.EmergencyStop = latest.emergency_stat != 0;
                            s.MotionPercent = latest.dCurMotionExecutionPercent;

                            int n = latest.jnt_num > 0 ? latest.jnt_num : 6;
                            if (n > 6) n = 6;
                            s.JointDeg = new double[n];
                            for (int i = 0; i < n; i++) s.JointDeg[i] = latest.jnt[i];

                            // base_pose = 基坐标位姿（mm/deg，ZYX）
                            s.CurrentPose = new Pose(latest.base_pose.x, latest.base_pose.y, latest.base_pose.z,
                                                     latest.base_pose.roll, latest.base_pose.pitch, latest.base_pose.yaw);
                            s.UpdateTime = DateTime.Now;
                        }
                    }
                }

                // 报警
                Mp212.ST_ALARM_LIST alarm;
                while (_session.AlarmHandler.TryDequeue(out alarm))
                {
                    lock (_stateLock)
                    {
                        if (alarm.nAlarmListNum > 0 && alarm.stlAlarmList != null && alarm.stlAlarmList.Length > 0)
                        {
                            var a = alarm.stlAlarmList[0];
                            _state.AlarmCode = (int)(a.nMainCode * 1000 + a.nSubCode);
                            _state.AlarmText = string.IsNullOrEmpty(a.szAlarmInfo) ? a.szCodeName : a.szAlarmInfo;
                        }
                        else
                        {
                            _state.AlarmCode = 0;
                            _state.AlarmText = "";
                        }
                        changed = true;
                    }
                }

                if (changed)
                {
                    RobotState snapshot;
                    lock (_stateLock) snapshot = _state.Clone();
                    StateChanged?.Invoke(this, snapshot);
                }
            }
            catch
            {
                // 轮询线程绝不抛异常
            }
        }

        // ---------------- 查询模式（状态推送不可用的兜底，SDK_NOTES §11） ----------------

        /// <summary>查询一次当前位姿（基坐标系）。失败返回 null；不打成功日志防刷屏。</summary>
        private Pose QueryPoseOnce()
        {
            var cs = new Mp212.ST_CS_INFO { nCsType = 1, nCsID = 0, nToolID = 0 };
            var hp = new Mp212.HRC_POSE();
            long ret = _session.Call("MP_GetRobotPose", () =>
                Mp212.MP_GetRobotPose(_session.Handle, cs, ref hp), quiet: true);
            if (ret != Mp212.MP_SUCCESS)
            {
                if ((DateTime.Now - _lastQueryWarnTick).TotalSeconds > 10)
                {
                    _lastQueryWarnTick = DateTime.Now;
                    _log.Warn(string.Format("MP_GetRobotPose 查询失败: 0x{0:X} {1}", ret, _session.TranslateError(ret)));
                }
                return null;
            }
            return new Pose(hp.pose.x, hp.pose.y, hp.pose.z, hp.pose.roll, hp.pose.pitch, hp.pose.yaw);
        }

        /// <summary>查询模式周期任务（300ms）：位姿 → RobotState；"运动中"= 位姿变化 &gt; 0.5mm。</summary>
        private void QueryTick(object state)
        {
            try
            {
                if (!IsConnected) return;
                var raw = QueryPoseOnce();
                if (raw == null) return;

                bool moving = _lastQueryPose != null && raw.DistanceTo(_lastQueryPose) > 0.5;

                // 欧拉角等价多解抑制：同一姿态有多种等价角度表示，控制器静止时反馈会在等价组间跳变。
                // 位置几乎不变时锁定姿态显示（纯旋转时 TCP 位置也会有微小变化，故以 0.05mm 为界）。
                Pose pose = raw;
                if (_lastQueryPose != null && !moving
                    && Math.Abs(raw.X - _lastQueryPose.X) < 0.05
                    && Math.Abs(raw.Y - _lastQueryPose.Y) < 0.05
                    && Math.Abs(raw.Z - _lastQueryPose.Z) < 0.05)
                {
                    pose = new Pose(_lastQueryPose.X, _lastQueryPose.Y, _lastQueryPose.Z,
                                    _lastQueryPose.Roll, _lastQueryPose.Pitch, _lastQueryPose.Yaw);
                }
                _lastQueryPose = raw;

                lock (_stateLock)
                {
                    var s = _state;
                    s.CurrentPose = pose;
                    s.Moving = moving;
                    s.ServoOn = _localServoOn;
                    s.EmergencyStop = _localEStop;
                    s.UpdateTime = DateTime.Now;
                }
                RobotState snapshot;
                lock (_stateLock) snapshot = _state.Clone();
                StateChanged?.Invoke(this, snapshot);
            }
            catch
            {
                // 查询线程绝不抛异常
            }
        }

        /// <summary>查询模式的到位判定：目标位姿比对优先，位姿稳定（连续 500ms 无变化）兜底。
        /// 超时时区分两种情况：机器人仍在运动（慢速大行程 MOVJ 超过预设超时）→ 自动延长等待；
        /// 已停止但未到位（如控制器报警拒动）→ 立即报错。</summary>
        private void WaitDoneByQuery(Pose target, int timeoutMs)
        {
            // 老固件坑位：机器人还在减速蠕动的最后 1mm 时（IN_ACTION 未结束）就下发下一段，
            // 控制器会报内部告警(532-x)拒动。因此"到位"必须等位置完全停稳（连续 1 秒位移≈0）。
            const double SettleDeltaMm = 0.05;  // 每次采样（100ms）位移 ≤0.05mm 视为静止
            const int SettleCount = 10;         // 连续 1 秒静止才算本段完成
            int deadline = Environment.TickCount + timeoutMs;
            int hardDeadline = Environment.TickCount + timeoutMs + 120000;   // 延长总上限 2 分钟
            var prev = QueryPoseOnce();
            bool moved = false;
            int stableCount = 0;
            while (true)
            {
                if (Environment.TickCount >= deadline)
                {
                    var fin = QueryPoseOnce();
                    bool nearFin = fin != null && target != null && fin.DistanceTo(target) <= _cfg.PoseToleranceMm;
                    if (nearFin && stableCount >= SettleCount) return;
                    bool stillMoving = fin != null && prev != null && fin.DistanceTo(prev) > SettleDeltaMm;
                    if (!stillMoving || Environment.TickCount >= hardDeadline)
                    {
                        // 已停住但没到位：大概率控制器拒动（报警/限位/碰撞检测），等待没有意义
                        throw new TimeoutException(
                            "运动已停止但未确认到位（查询模式，最后位姿: " +
                            (fin != null ? string.Format("x{0:F1} y{1:F1} z{2:F2}", fin.X, fin.Y, fin.Z) : "查询失败") +
                            "）。请检查示教器是否弹出报警（限位/碰撞/奇异点）并消警后重试。");
                    }
                    _log.Info("运动超时但位姿仍在变化（慢速大行程），自动延长等待…");
                    deadline = Environment.TickCount + timeoutMs;
                }

                Thread.Sleep(100);
                var cur = QueryPoseOnce();
                if (cur == null) continue;

                double delta = prev != null ? cur.DistanceTo(prev) : double.MaxValue;
                prev = cur;
                if (delta > SettleDeltaMm) { moved = true; stableCount = 0; }
                else stableCount++;

                bool near = target != null && cur.DistanceTo(target) <= _cfg.PoseToleranceMm;

                // 停稳判定：进入容差（有目标位姿）或确认运动过（无目标位姿）后，连续 1 秒位置不变
                if (((target != null && near) || moved) && stableCount >= SettleCount)
                {
                    lock (_stateLock) { _state.CurrentPose = cur; _state.Moving = false; _state.UpdateTime = DateTime.Now; }
                    return;
                }
            }
        }

        public void Dispose()
        {
            _pollTimer?.Dispose();
            _pollTimer = null;
            _queryTimer?.Dispose();
            _queryTimer = null;
            _statusDiagTimer?.Dispose();
            _statusDiagTimer = null;
            try { ExitRealTimeIfNeeded(); } catch { }
            // 会话的完整收尾由 MpsdkSession.Dispose 负责（逆序幂等）
        }
    }
}
