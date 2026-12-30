using System.Runtime.InteropServices;

namespace CanStudio.Interop
{
    /// <summary>ZLG USBCAN 标准帧对象（对应 ControlCAN.h 的 VCI_CAN_OBJ）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VciCanObj
    {
        public uint Id;
        public uint TimeStamp;
        public byte TimeFlag;
        public byte SendType;
        public byte RemoteFlag;
        public byte ExternFlag;
        public byte DataLen;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)]
        public byte[] Data;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] Reserved;
    }

    /// <summary>通道初始化参数（对应 VCI_INIT_CONFIG）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VciInitConfig
    {
        public uint AccCode;
        public uint AccMask;
        public uint Reserved;
        public byte Filter;
        public byte Timing0;
        public byte Timing1;
        public byte Mode;
    }

    /// <summary>板卡信息（对应 VCI_BOARD_INFO）。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi)]
    public struct VciBoardInfo
    {
        public ushort HwVersion;
        public ushort FwVersion;
        public ushort DrVersion;
        public ushort InVersion;
        public ushort IrqNum;
        public byte CanNum;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 20)]
        public string SerialNumber;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 40)]
        public string HwType;

        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 4)]
        public ushort[] Reserved;
    }

    /// <summary>ControlCAN.dll 的 P/Invoke 声明。</summary>
    public static class ControlCanNative
    {
        private const string Dll = "ControlCAN.dll";

        public const uint StatusOk = 1;

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_OpenDevice(uint deviceType, uint deviceIndex, uint reserved);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_CloseDevice(uint deviceType, uint deviceIndex);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_InitCAN(uint deviceType, uint deviceIndex, uint canIndex, ref VciInitConfig initConfig);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_StartCAN(uint deviceType, uint deviceIndex, uint canIndex);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_ResetCAN(uint deviceType, uint deviceIndex, uint canIndex);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_ClearBuffer(uint deviceType, uint deviceIndex, uint canIndex);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_GetReceiveNum(uint deviceType, uint deviceIndex, uint canIndex);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_Transmit(uint deviceType, uint deviceIndex, uint canIndex, VciCanObj[] send, uint length);

        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_Receive(uint deviceType, uint deviceIndex, uint canIndex,
            [Out] VciCanObj[] receive, uint length, int waitTime);

        /// <summary>枚举当前连接在系统上的设备，返回设备数量并填充数组。</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_FindUsbDevice([Out] VciBoardInfo[] info);

        /// <summary>读取板卡信息（硬件/固件/驱动/接口库版本、SN、硬件型号、通道数）。</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_ReadBoardInfo(uint deviceType, uint deviceIndex, ref VciBoardInfo info);

        /// <summary>读取指定通道的 CAN 控制器状态寄存器组（SJA1000 兼容）。</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_ReadCANStatus(uint deviceType, uint deviceIndex, uint canIndex, ref VciCanStatus status);

        /// <summary>读取最近一次总线错误信息（错误码、消极错误数据、仲裁丢失位）。</summary>
        [DllImport(Dll, CallingConvention = CallingConvention.StdCall)]
        public static extern uint VCI_ReadErrInfo(uint deviceType, uint deviceIndex, uint canIndex, ref VciErrInfo errorInfo);
    }

    /// <summary>CAN 控制器状态（对应 VCI_CAN_STATUS，SJA1000 寄存器快照）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VciCanStatus
    {
        public byte ErrInterrupt;   // 错误中断标志
        public byte RegMode;        // 模式寄存器 MOD
        public byte RegStatus;      // 状态寄存器 SR
        public byte RegALCapture;   // 仲裁丢失捕获 ALC
        public byte RegECCapture;   // 错误代码捕获 ECC
        public byte RegEWLimit;     // 错误警告限 EWL
        public byte RegRECounter;   // 接收错误计数器 RXERR
        public byte RegTECounter;   // 发送错误计数器 TXERR
        public uint Reserved;
    }

    /// <summary>总线错误详细信息（对应 VCI_ERR_INFO）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VciErrInfo
    {
        public uint ErrCode;                        // 错误码
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 3)]
        public byte[] PassiveErrData;               // 消极错误数据
        public byte ArLostErrData;                  // 仲裁丢失位置
    }
}
