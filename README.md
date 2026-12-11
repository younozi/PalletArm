# PalletArm — 码垛机械臂上位机

基于海康机器人 MPSDK（`MPSDK_PENDANT_V2.1.2_build20241119_svn1421681`，纯 C 接口 P/Invoke 绑定）的磁吸码垛上位机。
GOPT 装箱算法输出 JSON 剧本 → 本程序逐件执行「磁吸取—码放」八段动作。

当前完成度：**P0（连接/订阅/报警）+ P1（上电/消警/单点运动/急停）+ P2（剧本换算/FakeRobot 回放/三栏 UI）+ P4（视觉/传送带/规划预留接口）**。
P3（磁吸 IO 路径触发联调）需要真机，代码已预留（`usePathIoTrigger` 开关 + `TriggerIoOnPath`）。

## 1. 目录结构

```
PalletArm\
├─ PalletArm.sln                     # 全部项目 x64
├─ src\
│  ├─ PalletArm.Core\                # 业务层：几何换算/剧本/八段编排/任务执行/配置。禁止 SDK、禁止 UI
│  ├─ PalletArm.Mpsdk\               # 唯一接触 SDK 的项目（P/Invoke 绑定 Interop\MpsdkV212Interop.cs）：连接会话/运动/IO/回调
│  ├─ PalletArm.Vision\              # ManualVisionSource(可用) + 海康3D/MechEye/TCP 骨架
│  ├─ PalletArm.Conveyor\            # IoHandshakeConveyor(可用) + TcpConveyor 骨架
│  └─ PalletArm.App\                 # WPF 主程序（三栏 + 底部日志）
├─ tests\PalletArm.Tests\            # 自写断言跑批（无 NuGet）：坐标比对/编排/33 件 FakeRobot 回放
├─ config\                           # robot.json / pallet.json / io.json（含 _说明 字段）
├─ README.md
└─ SDK_NOTES.md                      # 已核实的 SDK 签名 + 与提示词文档的差异 + 待真机验证清单
```

分层规则：换机器人品牌只改 `PalletArm.Mpsdk`；换视觉/传送带只改对应项目；算法侧只碰 JSON 剧本。

## 2. 构建与运行

- IDE：Visual Studio（本机 VS 18 Community）打开 `PalletArm.sln`，选 `Debug|x64` 直接 F5。
- 命令行：
  ```
  "C:\Program Files\Microsoft Visual Studio\18\Community\MSBuild\Current\Bin\MSBuild.exe" PalletArm.sln /p:Configuration=Debug /p:Platform=x64
  ```
- 运行测试：
  ```
  tests\PalletArm.Tests\bin\x64\Debug\PalletArm.Tests.exe      # exit code 0 = 全过
  ```
- **目标框架说明**：本机当时只装了 .NET Framework 4.7.2 Developer Pack，六个 csproj 目前为 `v4.7.2`。装上 [.NET Framework 4.8 Developer Pack](https://dotnet.microsoft.com/download/dotnet-framework/net48) 后，把六个 csproj 的 `<TargetFrameworkVersion>` 改回 `v4.8` 即可（一行/项目，源码零改动；运行时本来就是 4.8）。
- SDK 路径已改为相对路径 `libs\MPSDK_V2.1.2\`（5 个运行时 DLL：MPSDK/libhrc/libssl/libcrypto/LibPGM 会自动拷到输出目录，陷阱 #6）。
- **版本说明**：现场控制器固件为 V2.1.2 基线，实测 V2.3.0 Windows SDK 连接握手后被控制器掐断（0x20002），故统一回退 V2.1.2（学长真机验证可连）。详见 SDK_NOTES §0。

## 3. 配置（config\）

| 文件 | 内容 | 要点 |
| --- | --- | --- |
| `robot.json` | ip/port/userType/**password**/速度/超时/订阅周期 | 密码只放这里（现为空，现场填写），日志自动脱敏 |
| `pallet.json` | 垛盘原点/取料点、安全高度 150、对位速度 30、磁吸延时 300ms、`toolOffsetZ`、回零关节角 | 所有速度/延时/安全高度都是配置项 |
| `io.json` | DO_Magnet / DI_BoxAtStop / DO_ConvStart / DO_ConvStop、轮询周期 | 信号名必须与控制器 IO 组态一致 |
| `planner.json` | GOPT Python 路径、GOPT 源码目录、`.pth` 权重路径、默认容器格数与 `cellMm` | 换机器或换模型权重只改此文件 |

`pallet.json` 两个字段现场标定时重点核对：
- `toolOffsetZ`（磁吸盘厚度）：放料 Z = 垛顶格高 + 吸盘厚度；
- `approachBlendRadiusMm`：SDK 头文件注释该字段取值 0-10（不是 20mm），真机验证后调整。

## 4. 真机验收流程（严格按顺序）

1. **连接**（P0）：填 `robot.json` 密码 → 连接 → 状态灯亮起、位姿 10Hz 刷新、报警列表可见。
2. **单点**（P1）：上电 → 消警 → 速度降到 20% → MOVL 到当前位姿 +Z10 → MOVJ 回原点。
3. **急停**（P1）：运动中按红色急停按钮，确认立即停（软停 `MP_StopPlanTrajectory`；硬件急停回路另测，验收要求 200ms 内停住）。
4. **单件取放**（P2）：造一个 1 件剧本，空载（不上料）走一遍八段动作，确认顺序/高度/磁吸时序。
5. **33 件回放**（P2）：`tests\...\PalletArm.Tests.exe` 全过后再上真料。先 20% 速度空跑整垛。
6. **磁吸路径触发**（P3）：V2.1.2 无路径百分比 IO 触发接口，`TriggerIoOnPath` 会记警告并忽略；磁吸统一走「分段阻塞运动 + WriteOutput」（现 Runner 即此方式）。

## 5. 已知 SDK 事实（详见 SDK_NOTES.md）

- 连接是 V2.1.2 纯 C 接口：`MP_ConnectCtrlWithIP(h, "ip:port")`，回调必须在连接**前** `MP_SetUserCallback` 注册；断开是 `MP_DisConnectCTRL`。
- **现场前置：示教器"通讯方式"必须切到 Socket**，否则连接被掐（0x20002 排查第一项）。
- 回调线程纪律：nLen 校验 → `Marshal.PtrToStructure` 解包 → 只写 ConcurrentQueue → UI 定时器/轮询线程取走。
- `csType=1` 才是基坐标系（0 是关节坐标系）；`cfg[3]` 必须用 `MP_GetRobotPose` 回填当前构型。
- 到位判定：下发 → 等 IN_ACTION（≤2s + 短行程复核）→ 等 ALREADY_STOP，超时自动 Stop 并抛异常。
- 收尾逆序幂等：SetMotorOff → ReleaseControlAccess → MP_DisConnectCTRL → MP_DestroyHandle（`_disposed` 防二次释放）。
- 应用启动用命名互斥量禁止多开（双客户端互抢控制权）。

## 6. 预留接口（P4）

| 接口 | 现状 | 接真设备时 |
| --- | --- | --- |
| `IVisionSource` | `ManualVisionSource` 读 JSON 可用；海康3D/MechEye/TCP 三个骨架 | 只改 `PalletArm.Vision` 两个文件 + `config/vision.json` |
| `IConveyor` | `IoHandshakeConveyor`（DI/DO 握手）可用；TcpConveyor 骨架 | 只改 `PalletArm.Conveyor` |
| `IPalletPlanner` | **已接入 GOPT 算法**（`GoptPalletPlanner` + `scripts/gopt_planner_service.py`），支持模式 A 批量规划生成剧本与模式 B 在线逐件码垛（`OnlinePalletRunner`） | 修改 `config/planner.json` 即可切换权重/容器 |

## 7. 上线前 Checklist

- [ ] `robot.json` 填现场密码，确认日志无明文密码（`logs\palletarm_*.log` 搜一遍）
- [ ] `pallet.json` 的 basePose/pickPose/homeJoints 现场示教标定
- [ ] `io.json` 信号名与控制器 IO 组态逐一核对（UI 可用 `ListSignalNames` 枚举比对）
- [ ] 急停回路（硬件）实测停机时间
- [ ] 磁吸 ON/OFF 延时按吸盘实测调整
- [ ] 输出目录确认 7 个 SDK DLL 齐全（双击闪退 = DLL 缺失或架构不符，陷阱 #6/#8）
