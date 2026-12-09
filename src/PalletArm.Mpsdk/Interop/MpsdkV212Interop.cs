using System;
using System.Runtime.InteropServices;
using System.Text;

namespace PalletArm.Mpsdk.Interop
{
    /// <summary>
    /// 海康 MPSDK V2.1.2 原生 C 接口 P/Invoke 绑定（单 MPSDK.dll，无托管封装）。
    /// 纪律（来自《二次开发说明.md》V2.1.2）：
    ///   1) 全部 __stdcall；返回值 int64_t（0=成功）；句柄 void*（IntPtr，失败返回 0）；
    ///   2) 结构体 4 字节对齐（Pack=4），使用前 memset 0（C# 结构体 new 即为 0）；
    ///   3) 连接字符串为 "IP:端口" 整串；
    ///   4) 回调必须在连接前注册，delegate 引用必须由调用方长期持有防 GC。
    /// </summary>
    public static class Mp212
    {
        // ---------------- 常量 ----------------
        public const long MP_SUCCESS = 0;
        public const int HRC_AXIS_NUM_MAX = 7;      // 机器人最大内轴数
        public const int HRC_EAXIS_NUM_MAX = 7;     // 最大外部轴数
        public const int ROBOT_MAX_AXIS_NUM = 7;
        public const int FEEDIN_MOTION_POS_MNUM = 50; // 运动队列单次最大点数

        // E_USER_TYPE
        public const int MP_USER_ADMIN = 0;
        public const int MP_USER_PROGRAMMER = 1;
        public const int MP_USER_OPERATOR = 2;

        // E_WORKING_MODE
        public const int MP_WORKING_MODE_MANUAL_LS = 0;
        public const int MP_WORKING_MODE_MANUAL_HS = 1;
        public const int MP_WORKING_MODE_AUTO = 2;

        // E_MOTOR_STATE
        public const int MP_MOTOR_STATE_DISABLE = 0;
        public const int MP_MOTOR_STATE_ENABLE = 1;
        public const int MP_MOTOR_STATE_ERROR = 2;

        // E_MOV_STATUS
        public const int MP_MOV_STATUS_ALREADY_STOP = 0;
        public const int MP_MOV_STATUS_IN_ACTION = 1;
        public const int MP_MOV_IN_STOP_PROCESS = 2;

        // E_CALLBACK_FUN_TYPE
        public const int MP_CALLBACK_FUN_ALARM = 0;
        public const int MP_CALLBACK_FUN_OUTPUT = 1;
        public const int MP_CALLBACK_FUN_PROGRAM_STATUS = 2;
        public const int MP_CALLBACK_FUN_ROBOT_STATUS = 3;
        public const int MP_CALLBACK_FUN_CONNECT_STATUS = 4;
        public const int MP_CALLBACK_FUN_MOTION_STATE = 5;

        // E_MOTION_MODE
        public const int E_MOTION_EQUILIBRIUM_MODE = 0;
        public const int E_MOTION_HIGH_PRECISION_MODE = 1;
        public const int E_MOTION_HIGH_SPEED_MODE = 2;

        // E_MOTION_POS_TYPE
        public const int MP_TARGET_POSE_JNT = 0;
        public const int MP_TARGET_POSE_EULER = 1;

        // E_EMERGENCY_STOP_CMD_TYPE
        public const int E_RECOVER_EMERGENCY_STOP = 0;
        public const int E_TRIGGER_EMERGENCY_STOP = 1;

        // E_JOG_DIR
        public const int MP_JOG_DIR_NEGATIVE = -1;
        public const int MP_JOG_DIR_STOP = 0;
        public const int MP_JOG_DIR_POSITIVE = 1;

        // E_IO_TYPE
        public const int MP_IO_DI = 0;
        public const int MP_IO_DO = 1;
        public const int MP_IO_GI = 2;
        public const int MP_IO_GO = 3;
        public const int MP_IO_NI = 4;
        public const int MP_IO_NO = 5;
        public const int MP_IO_RI = 6;
        public const int MP_IO_RO = 7;

        // E_IO_SIGNAL_TYPE
        public const int E_IO_IN_SIGNAL = 0;
        public const int E_IO_OUT_SIGNAL = 1;

        // HRC_CS_TYPE（坐标系类型：0~5 关-基-世-工-用-外）
        public const int CS_TYPE_JNT = 0;
        public const int CS_TYPE_BASE = 1;
        public const int CS_TYPE_WORLD = 2;
        public const int CS_TYPE_TOOL = 3;
        public const int CS_TYPE_USER = 4;
        public const int CS_TYPE_EXT = 5;

        // ---------------- 回调委托 ----------------

        /// <summary>void(__stdcall*)(void* pUser, void* pData, int nLen)。调用方必须长期持有 delegate 引用。</summary>
        [UnmanagedFunctionPointer(CallingConvention.StdCall)]
        public delegate void MP_CommonCallBack(IntPtr pUser, IntPtr pData, int nLen);

        // ---------------- 结构体（全部 Pack=4，与头文件一致） ----------------

        /// <summary>HRC_EULER：空间六维点，姿态 ZYX 欧拉角（mm / deg）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct HRC_EULER
        {
            public double x, y, z, roll, pitch, yaw;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct HRC_CS_SELECT
        {
            public int csType;   // 0~5 关-基-世-工-用-外
            public int csID;
        }

        /// <summary>HRC_POSE：机器人空间位姿唯一描述（136 字节）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct HRC_POSE
        {
            public HRC_EULER pose;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)] public int[] cfg;  // 构型枚举，保证逆解唯一
            public int turn;
            public HRC_CS_SELECT csSelect;
            public int toolID;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = HRC_EAXIS_NUM_MAX)] public double[] exjnt;
            public int exFlg;
        }

        /// <summary>HRC_JNT：关节目标（128 字节）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct HRC_JNT
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = HRC_AXIS_NUM_MAX)] public double[] jnt;
            public HRC_CS_SELECT csSelect;
            public int toolID;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = HRC_EAXIS_NUM_MAX)] public double[] exjnt;
            public int exFlg;
        }

        /// <summary>坐标系信息（查询位姿用，只支持 1~5，不支持关节坐标系）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_CS_INFO
        {
            public int nCsType;
            public int nCsID;
            public int nToolID;
        }

        /// <summary>用户切换（用户名/密码/类型，132 字节）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_USER_INFO
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szUserName;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szUserPwd;
            public int eUserType;
        }

        /// <summary>上下限值（软限位用）</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct ST_UNIT_DOUBLE_RANGE
        {
            public double dValidMinValue;   // 有效最小值
            public double dValidMaxValue;   // 有效最大值
        }

        /// <summary>软极限设定（MP_Public_Struct.h _SOFT_LIMIT_）：关节软极限[7] + 空间软限位[6]（X/Y/Z/R/P/W），26 个 double = 208 字节</summary>
        [StructLayout(LayoutKind.Sequential)]
        public struct ST_SOFT_LIMIT
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 7)] public ST_UNIT_DOUBLE_RANGE[] stJntAxisSoftLimit;   // ROBOT_MAX_AXIS_NUM=7
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 6)] public ST_UNIT_DOUBLE_RANGE[] stSpaceSoftLimit;     // ROBOT_AXIS_NUM=6
        }

        /// <summary>机器人实时状态（584 字节，订阅回调 pData 指向）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_ROBOT_STATUS
        {
            public int eServoState;              // E_MOTOR_STATE
            public int eProgramState;            // E_PROGRAM_STATE 0未加载 1已加载
            public int eMovStatus;               // E_MOV_STATUS
            public int emergency_stat;           // 急停按钮状态
            public int pendent_connect_button;
            public int controller_stat;
            public int jnt_num;
            public int exjnt_num;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = HRC_AXIS_NUM_MAX)] public double[] jnt;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = HRC_EAXIS_NUM_MAX)] public double[] exJnt;
            public HRC_EULER pose;
            public HRC_EULER base_pose;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = HRC_AXIS_NUM_MAX)] public long[] encode_pulse;
            public int safe_gate_stat;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string cur_project_name;
            public int nMotionModeState;         // 0不在运动SDK模式 1在
            public int nIOSimulationState;
            public int eLoadIdentifyStatus;
            public double dCurMotionExecutionPercent; // 不运动时可能 0.0/100.0/-1.0
            public ulong uUpdateTime;
        }

        /// <summary>告警信息（1300 字节）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_ALARM_INFO
        {
            public int nMainCode;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szCodeName;
            public int nSubCode;
            public int nAlarmGrade;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)] public string szAlarmInfo;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 512)] public string szRecoverInfo;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szTime;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szEndTime;
            public int nState;   // 0low 1rise 2high 3fall
            public int nShowGrade;
        }

        /// <summary>告警列表（回调数据，约 333KB，仅告警事件触发）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_ALARM_LIST
        {
            public int nAlarmListNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public ST_ALARM_INFO[] stlAlarmList;
        }

        /// <summary>实时运动队列状态（回调数据）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_MOTION_MOV_STATE
        {
            public int nPathID;
            public int nPreTargetID;    // 上一个已离开的运动点
            public int nNextTargetID;   // 目前前往的运动点
            public int nStopFlag;       // 0 未停止 1 停止
            public int nLeftPathNum;    // 剩余路径个数（含当前）
        }

        // ---- 运动队列参数 ----

        /// <summary>目标点信息（68 字节；EULER 时 arrTargetPos = x y z a b c）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_MOTION_TARGET_INFO
        {
            public int nTargetId;
            public int nAccelerationPercent;   // 0-100，0 不生效
            public int ePosType;               // MP_TARGET_POSE_JNT / MP_TARGET_POSE_EULER
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = ROBOT_MAX_AXIS_NUM)] public double[] arrTargetPos;
        }

        /// <summary>运动参数（36 字节；缺省项按头文件注释填默认值）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_MOTION_PARAM_INFO
        {
            public int nSpeedPercent;   // 1-100，预设速度传 0
            public int nBlendRadius;    // 0-10，预设交融传 0
            public int nToolId;         // Tool0 传 0
            public HRC_CS_SELECT stCsSelect;
            public int nWorkPieceId;    // 无工件传 -1
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)] public int[] szRes;
        }

        /// <summary>运动点位和参数（108 字节）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_MOTION_MOV_PARAM
        {
            public int nPathID;
            public ST_MOTION_TARGET_INFO stMotionTarget;
            public ST_MOTION_PARAM_INFO stMotionParam;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_MOTION_MOVL_PARAM_LIST
        {
            public int nTargetNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = FEEDIN_MOTION_POS_MNUM)] public ST_MOTION_MOV_PARAM[] stMotionMovParam;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_MOTION_MOVJ_PARAM_LIST
        {
            public int nTargetNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = FEEDIN_MOTION_POS_MNUM)] public ST_MOTION_MOV_PARAM[] stMotionMovParam;
        }

        // ---- IO ----

        /// <summary>IO 电平参数（按值传参，8 字节，无字符串）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_IO_LEVEL_PARAM
        {
            public int nKey;     // 设备唯一标识符
            public int eType;    // E_IO_SIGNAL_TYPE
        }

        /// <summary>Integer IO 属性（szIOName + nKey + eType）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_INT_IO_ATTR
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szIOName;
            public int nKey;
            public int eType;    // E_IO_TYPE
        }

        /// <summary>IO 属性信息</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_IO_ATTRIBUTE
        {
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szIOName;
            public int nKey;
            public int eType;    // E_IO_TYPE
        }

        /// <summary>IO 属性列表（查询全部组态 IO，约 20KB）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_IO_ATTRIBUTE_LIST
        {
            public int nNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 500)] public ST_IO_ATTRIBUTE[] stIOAttrList;
        }

        /// <summary>Integer IO 电平查询请求（按值传参）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_INT_LEVEL_QUERY
        {
            public int nNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public ST_INT_IO_ATTR[] stIntIOAttrList;
        }

        /// <summary>Integer IO 电平信息</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_INT_LEVEL_INFO
        {
            public ST_INT_IO_ATTR stIntIOAttr;
            public int nValue;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Ansi)]
        public struct ST_INT_LEVEL_INFO_LIST
        {
            public int nNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 16)] public ST_INT_LEVEL_INFO[] stLevelInfoList;
        }

        /// <summary>消除告警</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_ELIMINATE_ALARM
        {
            public int nAlarmMainCode;
            public int nAlarmSubCode;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 2)] public int[] szResData;
        }

        /// <summary>点动控制（目前只支持六轴，nAxisNum=6）</summary>
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public struct ST_AXIS_DIR
        {
            public int nAxisNum;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = ROBOT_MAX_AXIS_NUM)] public int[] szAxisDir; // E_JOG_DIR
        }

        // ---------------- API（全部 __stdcall，返回 int64_t） ----------------

        const string Dll = "MPSDK.dll";
        const CallingConvention CC = CallingConvention.StdCall;

        // 句柄与连接
        [DllImport(Dll, CallingConvention = CC)] public static extern IntPtr MP_CreateHandle();
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_DestroyHandle(IntPtr h);
        [DllImport(Dll, CallingConvention = CC, CharSet = CharSet.Ansi)]
        public static extern long MP_ConnectCtrlWithIP(IntPtr h, string pConnectInfo); // "IP:端口"
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_DisConnectCTRL(IntPtr h);

        // 回调（连接前注册）
        [DllImport(Dll, CallingConvention = CC)]
        public static extern long MP_SetUserCallback(IntPtr h, int eType, MP_CommonCallBack fCallback, IntPtr pUserData);
        [DllImport(Dll, CallingConvention = CC)]
        public static extern long MP_SubscribeRobotStatusMsg(IntPtr h, uint uPublishTime, MP_CommonCallBack fCallback, IntPtr pUserData);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_TriggerRobotStatusRequire(IntPtr h);

        // 控制权 / 用户
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_RequestControlAccess(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_ReleaseControlAccess(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SwitchUser(IntPtr h, ref ST_USER_INFO pSwitchUser);

        // 伺服 / 消警 / 急停 / 停止
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetMotorOn(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetMotorOff(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_EliminateAllAlarm(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_EliminateAlarm(IntPtr h, ref ST_ELIMINATE_ALARM pAlarm);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetEmergencyStop(IntPtr h, int eEmergencyStopType);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_StopRobotMotion(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_StopPlanTrajectory(IntPtr h);

        // 工作模式 / 速度
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetWorkMode(IntPtr h, out int pWorkMode);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetWorkMode(IntPtr h, int eWorkMode);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetSpeedPercent(IntPtr h, out int pSpeedPercent);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetSpeedPercent(IntPtr h, int nSpeedPercent);

        // 参数管理：软限位（关节软极限 + 空间软限位，MP_Public_API.h:818/829）
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetAxleSoftLimit(IntPtr h, ref ST_SOFT_LIMIT pAxleSoftLimit);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetAxleSoftLimit(IntPtr h, ref ST_SOFT_LIMIT pAxleSoftLimit);

        // 位姿 / 关节（单点运动）
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_MovToPresetPoseWithJnt(IntPtr h, ref HRC_JNT pPresetJnt);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_MovToPresetPoseWithPose(IntPtr h, ref HRC_POSE pPresetPose);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetRobotPose(IntPtr h, ST_CS_INFO pCSInfo, ref HRC_POSE pPose);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_ConvertPoseToJnt(IntPtr h, ref HRC_POSE pPoseInfo, ref HRC_JNT pJntInfo);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_ConvertJntToPose(IntPtr h, ref HRC_JNT pJntInfo, ref HRC_POSE pPoseInfo);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetJogMotion(IntPtr h, ref ST_AXIS_DIR pAxisDir);

        // 实时运动队列（MP_Motion_API.h）
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_EnterRealTimeMotionMode(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_ExitRealTimeMotionMode(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_ChangeRunMode(IntPtr h, int eMode);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_MovlPosToMotionQueue(IntPtr h, ref ST_MOTION_MOVL_PARAM_LIST pMotionMovlParam);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_MovjPosToMotionQueue(IntPtr h, ref ST_MOTION_MOVJ_PARAM_LIST pMotionMovjParam);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_StartExecuteMotionQueue(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_StopExecuteMotionQueue(IntPtr h);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_ClearMotionQueue(IntPtr h);

        // IO（MP_SetIOLevelsByKey 的结构体按值传参）
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_SetIOLevelsByKey(IntPtr h, ST_IO_LEVEL_PARAM stIOLevelParam, long nValue);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetConfigIOIntegerLevelStateList(IntPtr h, ST_INT_LEVEL_QUERY stIOLevelQuery, ref ST_INT_LEVEL_INFO_LIST pIOLevelList);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetConfigIOAttributeList(IntPtr h, ref ST_IO_ATTRIBUTE_LIST pIOAttributeList);
        [DllImport(Dll, CallingConvention = CC)] public static extern long MP_GetSDKVersion(byte[] szVersion);

        /// <summary>取 SDK 版本字符串（64 字节缓冲）</summary>
        public static string GetSdkVersion()
        {
            var buf = new byte[64];
            try
            {
                if (MP_GetSDKVersion(buf) == MP_SUCCESS)
                {
                    int n = Array.IndexOf(buf, (byte)0);
                    if (n < 0) n = buf.Length;
                    return Encoding.ASCII.GetString(buf, 0, n);
                }
            }
            catch { }
            return "未知";
        }
    }
}
