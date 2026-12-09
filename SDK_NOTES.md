# SDK_NOTES — PalletArm 实际使用的 MPSDK 接口备忘（V2.1.2）

> SDK：`MPSDK_PENDANT_V2.1.2_build20241119_svn1421681`（与现场控制器固件 V2.1.2_1444184_20241223 匹配）
> 根目录：`C:\Users\33639\Desktop\code\HARMasterPro\Applications\Win64\MPSDK\MPSDK_V2.1.2`（只读，禁止改动）
> 绑定方式：**纯 C 接口 P/Invoke**（`src\PalletArm.Mpsdk\Interop\MpsdkV212Interop.cs`），无托管封装。
> 本文所有签名均已在 `include\*.h` 中逐一核对。V2.3 时代的旧备忘已整体替换。

## 0. 为什么从 V2.3 回退 V2.1.2（重要结论）

- **版本矩阵（实测/旁证）**：V2.1.2 SDK ✅能连 V2.1.2 控制器（学长真机验证）；V2.4.0 Linux（GitHub hikrobot_ros2 作者）✅能用新 API 连 V2.1.2 控制器；**V2.3.0 Windows ❌连接握手后被控制器掐断（0x20002）**。
- **0x20002 现象**：示教器日志显示 "operator 登录成功 → 同秒离线"，证明 TCP+登录通、握手后被掐。已排除 IP/端口/DLL 缺失/连接参数填法（与 ROS2 作者实现逐行一致）。
- **结论**：两头通、中间不通 = V2.3.0 Windows SDK 自身与 V2.1.2 固件的兼容问题。现场统一用 V2.1.2。

## 1. V2.1.2 全局纪律（来自《二次开发说明.md》）

| 项 | 内容 |
| --- | --- |
| 调用约定 | 全部 `int64_t __stdcall`（返回 0=成功），C# 用 `CallingConvention.StdCall` |
| 句柄 | `void*`（C# `IntPtr`），`MP_CreateHandle()` 失败返回 null |
| 结构体对齐 | **4 字节对齐**（C# `Pack=4`），使用前 memset 0（C# new 即为 0） |
| 连接字符串 | `"IP:端口"` 整串（如 `"192.168.2.64:9000"`） |
| 回调时机 | **必须在连接【前】** `MP_SetUserCallback` 注册；delegate 引用长期持有防 GC |
| 句柄上限 | 同一控制器最多 5 个句柄 |
| 错误码释义 | V2.1.2 **没有** `MP_GetErrorCodeInfo`，翻译走本地兜底表（MpsdkSession.FallbackErrors） |

## 2. 连接与生命周期（MP_Public_API.h）

- `MP_CreateHandle()` → `MP_SetUserCallback(h, E_CALLBACK_FUN_TYPE, MP_CommonCallBack, void*)`（连接前：ALARM=0 / ROBOT_STATUS=3 / CONNECT_STATUS=4 / MOTION_STATE=5）
- `MP_ConnectCtrlWithIP(h, "ip:port")`（MP_Public_API.h）
- `MP_SubscribeRobotStatusMsg(h, uPublishTime_ms, MP_CommonCallBack, void*)`（连接后订阅，pData = `ST_ROBOT_STATUS*`）
- `MP_RequestControlAccess(h)` / `MP_ReleaseControlAccess(h)`
- `MP_SwitchUser(h, ST_USER_INFO*)`；`ST_USER_INFO{szUserName[64], szUserPwd[64], eUserType}`（MP_Public_Struct.h:73-78）
  - `E_USER_TYPE`：ADMIN=0 / PROGRAMMER=1 / OPERATOR=2；用户名与示教器登录名一致（programmer / operator / administrator）
- `MP_EliminateAllAlarm(h)`；`MP_SetWorkMode(h, E_WORKING_MODE)`（MANUAL_LS=0 / MANUAL_HS=1 / AUTO=2）
- 上/下电：`MP_SetMotorOn` / `MP_SetMotorOff`
- 急停：`MP_SetEmergencyStop(h, E_EMERGENCY_STOP_CMD_TYPE)`（0 恢复 / 1 触发，软急停）
- 停止：`MP_StopPlanTrajectory(h)`（预设运动）、`MP_StopRobotMotion(h)`、实时队列 `MP_StopExecuteMotionQueue(h)`
- 速度：`MP_SetSpeedPercent(h, int)` / `MP_GetSpeedPercent(h, out int)`（1-100）
- **断开是 `MP_DisConnectCTRL`（大写 CTRL）**，不是 V2.3 的 `MP_DisconnectRobot`
- 收尾逆序：`MP_SetMotorOff → MP_ReleaseControlAccess → MP_DisConnectCTRL → MP_DestroyHandle`

## 3. 机器人状态（MP_Public_Struct.h:446-468 `ST_ROBOT_STATUS`）

- `eServoState`：`E_MOTOR_STATE{DISABLE=0, ENABLE=1, ERROR=2}`
- `eMovStatus`：`E_MOV_STATUS{ALREADY_STOP=0, IN_ACTION=1, IN_STOP_PROCESS=2}`
- `emergency_stat`（int，非 0 = 急停）、`jnt_num`、`jnt[7]`（度）、`exJnt[7]`
- `pose` / `base_pose`：`HRC_EULER{x,y,z,roll,pitch,yaw}`（mm/deg，ZYX；base_pose 为基坐标系位姿）
- `nMotionModeState`：0 不在运动 SDK 模式 / 1 在
- `dCurMotionExecutionPercent`：当前动作百分比（不运动时可能 0.0/100.0/-1.0）
- 回调解包：C# `Marshal.PtrToStructure`（结构体全 blittable 布局可用），nLen 异常则丢弃计数

## 4. 运动（单段，阻塞式码垛主路径）

- 位姿移动（MOVL）：`MP_MovToPresetPoseWithPose(h, HRC_POSE*)`（MP_Public_API.h:591）
- 关节移动（MOVJ）：`MP_MovToPresetPoseWithJnt(h, HRC_JNT*)`（:581）
- 位姿→关节：`MP_ConvertPoseToJnt(h, HRC_POSE*, HRC_JNT*)`（:1786）
- 读位姿/构型：`MP_GetRobotPose(h, ST_CS_INFO{按值}, HRC_POSE*)`（:1753）
  - `HRC_CS_SELECT.csType`：0 关节 / **1 基坐标** / 2 世界 / 3 工 / 4 用 / 5 外（MP_Public_Algo.h:85）
  - `HRC_POSE.cfg[3]`：必须用 `MP_GetRobotPose` 回填当前构型（留 0 会逆解不唯一、手臂大幅翻转）
  - `HRC_JNT.jnt[7]` / `HRC_POSE.exjnt[7]`：`HRC_AXIS_NUM_MAX=7`、`HRC_EAXIS_NUM_MAX=7`
- 点动：`MP_SetJogMotion(h, ST_AXIS_DIR{nAxisNum=6, szAxisDir[7]:E_JOG_DIR{-1/0/1}})`（:612）
- 点动前置无需设点动坐标系（V2.3 才有 MP_SetJogCoordSystem）

## 5. 到位判定（不变，SDK_NOTES §6 原则沿用）

```
下发 → 轮询 eMovStatus == IN_ACTION（≤2s；超时后若 dCurMotionExecutionPercent≥99.9
       或位姿误差 < 容差，视为已完成，否则判定下发失败）
     → 轮询 eMovStatus == ALREADY_STOP（超时视为卡死：立即停 + 抛异常）
```

订阅周期 1000ms，极短行程可能在两个回调之间完成——超时后必须做"已到点"复核。

## 6. 实时运动队列（码垛连续轨迹，MP_Motion_API.h）

```
MP_EnterRealTimeMotionMode(h)          :36
MP_ChangeRunMode(h, E_MOTION_MODE)     :57   // 平衡0/高精度1/高速2
MP_ClearMotionQueue(h)                 :130
MP_MovlPosToMotionQueue(h, ST_MOTION_MOVL_PARAM_LIST*)  :67  // MOVJ 同参 :78
MP_StartExecuteMotionQueue(h)          :110
… MP_StopExecuteMotionQueue / MP_ExitRealTimeMotionMode 逆序退出
```

- `ST_MOTION_MOVL_PARAM_LIST{nTargetNum, stMotionMovParam[50]}`；单次最多 50 点（`FEEDIN_MOTION_POS_MNUM`）
- `ST_MOTION_MOV_PARAM{nPathID, stMotionTarget{nTargetId, nAccelerationPercent(0=不生效), ePosType(JNT=0/EULER=1), arrTargetPos[7]}, stMotionParam{nSpeedPercent(0=按工程设置), nBlendRadius(0-10), nToolId, stCsSelect, nWorkPieceId(-1=无), szRes[4]}}`
- **V2.1.2 队列无绝对笛卡尔速度（mm/s）字段**（V2.3 的 dLinearSpeed 是 V2.2+ 才加的），EnqueueLinear 的 linearSpeedMmS 回退为工程设置速度并警告
- 队列状态回调：`MP_CALLBACK_FUN_MOTION_STATE` → `ST_MOTION_MOV_STATE{nPathID, nPreTargetID, nNextTargetID, nStopFlag(0/1), nLeftPathNum}`（MP_Public_Struct.h:1535-1542）

## 7. IO（MP_Public_API.h:1185-1332）

V2.1.2 按**设备 Key** 寻址（V2.3 才按信号名），名称→Key 映射先拉组态缓存：

- 组态：`MP_GetConfigIOAttributeList(h, ST_IO_ATTRIBUTE_LIST*)` → `ST_IO_ATTRIBUTE{szIOName[32], nKey, eType}`（E_IO_TYPE：DI=0/DO=1/GI=2/GO=3/NI=4/NO=5/RI=6/RO=7）
- 读电平：`MP_GetConfigIOIntegerLevelStateList(h, ST_INT_LEVEL_QUERY{按值}, ST_INT_LEVEL_INFO_LIST*)` → `nValue`（1=通）
- 写电平：`MP_SetIOLevelsByKey(h, ST_IO_LEVEL_PARAM{nKey, eType=E_IO_SIGNAL_TYPE{IN=0/OUT=1}}{按值}, int64 nValue)`
- 订阅电平：`MP_SubscribeIOLevelsByKeyMsg(h, ST_SUBSCRIBE_IO_LEVEL_MSG_PARAM, MP_CommonCallBack, void*)` → `ST_DEVICE_IO_LEVEL{nValue, nErrorCode}`
- **运动中 IO 触发（路径百分比）V2.1.2 无对应接口**（V2.2.0+ 才有 MP_SetIOTriggerDuringMotion）→ `MpsdkIoService.TriggerIoOnPath` 记警告并忽略；码垛 Runner 实际用「分段阻塞运动 + WriteOutput」

## 8. 运行时 DLL（与 exe 同目录，5 个，缺一闪退）

`MPSDK.dll`（主库，P/Invoke 目标）、`libhrc.dll`、`libssl-1_1-x64.dll`、`libcrypto-1_1-x64.dll`、`LibPGM_v120_x64_release.dll`（全部来自 `MPSDK_V2.1.2\runtime\`）。

## 9. 其他已核实事实

- V2.1.2 无 C# 托管封装（V2.3 的 MP_Public_NET.dll 在该版本不存在），Core/App 层不感知差异——分层铁律生效
- `MP_SUCCESS=0`；错误码判断统一 `ret != 0`；释义查 `MpsdkSession.FallbackErrors`（重点 0x20002/0x9000x）
- MPSDK 不提供视觉/点云/传送带跟踪/编码器同步接口，对应能力按抽象接口 + 假实现预留
- **现场前置条件：示教器"通讯方式"必须切到 Socket**（否则连接被拒/掐断——0x20002 排查第一项）

## 10. 待真机验证（代码中已标 TODO）

1. `MP_MovToPresetPoseWithPose` 是否等价 MOVL（直线插补）——Demo 只有 WithJnt 示例
2. `nBlendRadius` 的实际单位与上限（头文件注释 0-10）
3. `MP_GetConfigIOIntegerLevelStateList` 的 nKey 是否必须精确匹配组态（当前名称+key=0 组合）
4. `dCurMotionExecutionPercent` 在各运动类型下的取值边界（短行程到位复核依赖它）
5. 软急停 `MP_SetEmergencyStop` 与 `MP_StopPlanTrajectory` 的停机时间差异（验收要求 200ms 内停住）
6. `ST_ROBOT_STATUS.emergency_stat` 的具体取值约定（当前按非 0 = 急停处理）
