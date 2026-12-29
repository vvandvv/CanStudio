using System;
using System.Text;

namespace CanStudio.Panel
{
    /// <summary>按 DBC 规则在报文数据区读写信号原始值。</summary>
    public static class SignalCodec
    {
        /// <summary>物理值换算成原始值（考虑 factor / offset）。</summary>
        public static long PhysicalToRaw(SignalDef signal, double physical)
        {
            double factor = signal.Factor == 0 ? 1 : signal.Factor;
            double raw = (physical - signal.Offset) / factor;
            return (long)Math.Round(raw, MidpointRounding.AwayFromZero);
        }

        /// <summary>原始值换算成物理值。</summary>
        public static double RawToPhysical(SignalDef signal, long raw)
        {
            return raw * (signal.Factor == 0 ? 1 : signal.Factor) + signal.Offset;
        }

        /// <summary>把原始值写入数据区（其余位保持原样）。</summary>
        public static void Encode(byte[] payload, SignalDef signal, long raw)
        {
            if (payload == null || signal == null) return;

            ulong value = (ulong)raw;
            int length = signal.Length;

            if (signal.Order == ByteOrder.Intel)
            {
                for (int i = 0; i < length; i++)
                {
                    int bit = signal.StartBit + i;
                    int byteIndex = bit / 8;
                    int bitInByte = bit % 8;
                    if (byteIndex < 0 || byteIndex >= payload.Length) continue;

                    bool set = ((value >> i) & 1UL) != 0;
                    if (set) payload[byteIndex] = (byte)(payload[byteIndex] | (1 << bitInByte));
                    else payload[byteIndex] = (byte)(payload[byteIndex] & ~(1 << bitInByte));
                }
                return;
            }

            int motorolaBit = signal.StartBit;
            for (int i = 0; i < length; i++)
            {
                int byteIndex = motorolaBit / 8;
                int bitInByte = motorolaBit % 8;
                if (byteIndex >= 0 && byteIndex < payload.Length)
                {
                    bool set = ((value >> (length - 1 - i)) & 1UL) != 0;
                    if (set) payload[byteIndex] = (byte)(payload[byteIndex] | (1 << bitInByte));
                    else payload[byteIndex] = (byte)(payload[byteIndex] & ~(1 << bitInByte));
                }

                if (motorolaBit % 8 == 0) motorolaBit += 15;
                else motorolaBit -= 1;
            }
        }

        /// <summary>从数据区读出原始值。</summary>
        public static long Decode(byte[] payload, SignalDef signal)
        {
            if (payload == null || signal == null) return 0;

            ulong value = 0;
            int length = signal.Length;

            if (signal.Order == ByteOrder.Intel)
            {
                for (int i = 0; i < length; i++)
                {
                    int bit = signal.StartBit + i;
                    int byteIndex = bit / 8;
                    int bitInByte = bit % 8;
                    if (byteIndex < 0 || byteIndex >= payload.Length) continue;
                    if (((payload[byteIndex] >> bitInByte) & 1) != 0) value |= 1UL << i;
                }
                return (long)value;
            }

            int motorolaBit = signal.StartBit;
            for (int i = 0; i < length; i++)
            {
                int byteIndex = motorolaBit / 8;
                int bitInByte = motorolaBit % 8;
                if (byteIndex >= 0 && byteIndex < payload.Length && ((payload[byteIndex] >> bitInByte) & 1) != 0)
                {
                    value |= 1UL << (length - 1 - i);
                }

                if (motorolaBit % 8 == 0) motorolaBit += 15;
                else motorolaBit -= 1;
            }
            return (long)value;
        }

        /// <summary>原始值对应的文字（若信号定义了 values 对照）。</summary>
        public static string DescribeRaw(SignalDef signal, long raw)
        {
            string text;
            if (signal != null && signal.Values != null && signal.Values.TryGetValue(raw, out text)) return text;
            return raw.ToString();
        }

        /// <summary>数据区的十六进制文本。</summary>
        public static string ToHexText(byte[] payload)
        {
            if (payload == null || payload.Length == 0) return string.Empty;
            var builder = new StringBuilder(payload.Length * 3);
            for (int i = 0; i < payload.Length; i++)
            {
                if (i > 0) builder.Append(' ');
                builder.Append(payload[i].ToString("X2"));
            }
            return builder.ToString();
        }
    }
}
