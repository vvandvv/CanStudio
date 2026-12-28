using System;
using System.Linq;

namespace CanStudio.Can
{
    /// <summary>设备类型条目（对应 VCI 的 DeviceType 取值）。</summary>
    public sealed class DevTypeItem
    {
        public string Name { get; private set; }
        public uint Value { get; private set; }

        public DevTypeItem(string name, uint value)
        {
            Name = name;
            Value = value;
        }

        public override string ToString()
        {
            return Name;
        }
    }

    /// <summary>波特率与 SJA1000 定时寄存器值（16 MHz 时钟）。</summary>
    public sealed class BaudRateItem
    {
        public string Name { get; private set; }
        public byte Timing0 { get; private set; }
        public byte Timing1 { get; private set; }

        public BaudRateItem(string name, byte t0, byte t1)
        {
            Name = name;
            Timing0 = t0;
            Timing1 = t1;
        }

        public override string ToString()
        {
            return Name;
        }
    }

    public static class CanCatalog
    {
        public static readonly DevTypeItem[] DeviceTypes =
        {
            new DevTypeItem("USBCAN-II / II+（2 通道）", 4),
            new DevTypeItem("USBCAN-I（1 通道）", 3),
            new DevTypeItem("USBCAN-E-U（1 通道）", 20),
            new DevTypeItem("USBCAN-2E-U（2 通道）", 21)
        };

        public static readonly BaudRateItem[] BaudRates =
        {
            new BaudRateItem("1000 kbps", 0x00, 0x14),
            new BaudRateItem("800 kbps", 0x00, 0x16),
            new BaudRateItem("500 kbps", 0x00, 0x1C),
            new BaudRateItem("250 kbps", 0x01, 0x1C),
            new BaudRateItem("125 kbps", 0x03, 0x1C),
            new BaudRateItem("100 kbps", 0x04, 0x1C),
            new BaudRateItem("50 kbps", 0x09, 0x1C),
            new BaudRateItem("20 kbps", 0x18, 0x1C),
            new BaudRateItem("10 kbps", 0x31, 0x1C)
        };

        /// <summary>按名称查找波特率，找不到返回 null。</summary>
        public static BaudRateItem FindBaudRate(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;

            var target = name.Trim();
            foreach (var item in BaudRates)
            {
                if (string.Equals(item.Name, target, StringComparison.OrdinalIgnoreCase)) return item;
            }

            // 兼容 "500k"、"500" 这类简写
            var digits = new string(target.TakeWhile(char.IsDigit).ToArray());
            if (digits.Length > 0)
            {
                foreach (var item in BaudRates)
                {
                    if (item.Name.StartsWith(digits + " ", StringComparison.Ordinal)) return item;
                }
            }

            return null;
        }

        /// <summary>按设备类型值查找显示名称，找不到返回通用名称。</summary>
        public static string DeviceTypeName(uint value)
        {
            foreach (var item in DeviceTypes)
            {
                if (item.Value == value) return item.Name;
            }
            return "未识别设备（类型 " + value + "）";
        }

        /// <summary>按设备类型推断通道数量。</summary>
        public static int ChannelCountOf(uint deviceType)
        {
            if (deviceType == 4 || deviceType == 21) return 2;
            return 1;
        }
    }
}
