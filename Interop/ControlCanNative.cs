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
    }
}
