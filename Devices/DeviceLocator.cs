using System;
using System.Collections.Generic;
using CanStudio.Can;
using CanStudio.Interop;

namespace CanStudio.Devices
{
    /// <summary>系统上检测到的一块 CAN 设备。</summary>
    public sealed class DiscoveredDevice
    {
        public string Name { get; set; }
        public uint Type { get; set; }
        public uint Index { get; set; }
        public int ChannelCount { get; set; }
        public string Serial { get; set; }
        public string HardwareType { get; set; }

        public override string ToString()
        {
            var text = Name;
            if (!string.IsNullOrWhiteSpace(Serial)) text += "  [" + Serial.Trim() + "]";
            return text;
        }
    }

    /// <summary>枚举系统中现有的 CAN 设备。</summary>
    public static class DeviceLocator
    {
        /// <summary>依次尝试的设备类型，用于枚举接口不可用时的探测。</summary>
        private static readonly uint[] ProbeTypes = { 4, 3, 21, 20 };

        public static List<DiscoveredDevice> Discover()
        {
            var found = new List<DiscoveredDevice>();

            try
            {
                var boards = new VciBoardInfo[50];
                uint count = ControlCanNative.VCI_FindUsbDevice(boards);
                if (count > 0 && count <= boards.Length)
                {
                    for (int i = 0; i < count; i++)
                    {
                        var board = boards[i];
                        var hwType = (board.HwType ?? string.Empty).Trim();
                        uint type = MapDeviceType(hwType, board.CanNum);
                        int channels = board.CanNum > 0 ? board.CanNum : CanCatalog.ChannelCountOf(type);

                        found.Add(new DiscoveredDevice
                        {
                            Name = BuildName(hwType, type, (uint)i),
                            Type = type,
                            Index = (uint)i,
                            ChannelCount = Math.Max(1, channels),
                            Serial = (board.SerialNumber ?? string.Empty).Trim(),
                            HardwareType = hwType
                        });
                    }
                }
            }
            catch
            {
                // 部分驱动没有实现该函数，继续走探测流程
            }

            if (found.Count == 0) found.AddRange(Probe());

            return found;
        }

        /// <summary>逐个尝试打开已知设备类型，用于没有枚举接口的驱动。</summary>
        private static List<DiscoveredDevice> Probe()
        {
            var list = new List<DiscoveredDevice>();

            foreach (var type in ProbeTypes)
            {
                bool opened;
                try
                {
                    opened = ControlCanNative.VCI_OpenDevice(type, 0, 0) == ControlCanNative.StatusOk;
                }
                catch
                {
                    return list;
                }

                if (!opened) continue;

                try
                {
                    ControlCanNative.VCI_CloseDevice(type, 0);
                }
                catch
                {
                }

                list.Add(new DiscoveredDevice
                {
                    Name = CanCatalog.DeviceTypeName(type),
                    Type = type,
                    Index = 0,
                    ChannelCount = CanCatalog.ChannelCountOf(type),
                    Serial = string.Empty,
                    HardwareType = string.Empty
                });
            }

            return list;
        }

        private static uint MapDeviceType(string hwType, byte canNum)
        {
            var text = (hwType ?? string.Empty).ToUpperInvariant();

            if (text.Contains("2E") || text.Contains("2E-U")) return 21;
            if (text.Contains("E-U") || text.Contains("EU")) return 20;
            if (text.Contains("CANALYST")) return 4;
            if (text.Contains("USBCAN-II") || text.Contains("USBCAN II")) return 4;
            if (text.Contains("USBCAN-I") || text.Contains("USBCAN I")) return 3;

            // 名称无法识别时按通道数推断：2 通道多为 USBCAN-II，1 通道为 USBCAN-I
            return canNum >= 2 ? 4u : 3u;
        }

        private static string BuildName(string hwType, uint type, uint index)
        {
            var baseName = string.IsNullOrWhiteSpace(hwType) ? CanCatalog.DeviceTypeName(type) : hwType;

            // 去掉型号中的中文说明与并列写法，避免出现过长或带路径字符的文件名
            int bracket = baseName.IndexOf('（');
            if (bracket > 0) baseName = baseName.Substring(0, bracket).Trim();

            int slash = baseName.IndexOf(" / ", StringComparison.Ordinal);
            if (slash > 0) baseName = baseName.Substring(0, slash).Trim();

            if (index > 0) baseName += " #" + (index + 1);
            return baseName;
        }
    }
}
