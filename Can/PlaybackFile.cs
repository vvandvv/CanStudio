using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace CanStudio.Can
{
    /// <summary>回放文件里的一条报文：与上一帧的间隔 + 帧内容。</summary>
    public sealed class PlaybackItem
    {
        public long DtMs { get; set; }
        public uint Channel { get; set; }
        public uint Id { get; set; }
        public bool Extended { get; set; }
        public bool Remote { get; set; }
        public int Dlc { get; set; }
        public byte[] Data { get; set; }

        public PlaybackItem()
        {
            Data = new byte[0];
        }
    }

    /// <summary>
    /// 读取回放 CSV。支持两种表头：
    /// 1) 录制产生的 dt_ms,ch,id,ext,rtr,dlc,data（按间隔回放）
    /// 2) 列表导出的 Time,Channel,Dir,Type,Id,Dlc,Data（按时间列算间隔）
    /// </summary>
    public static class PlaybackFile
    {
        public static List<PlaybackItem> Load(string path)
        {
            var items = new List<PlaybackItem>();
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0) return items;

            var header = lines[0].TrimStart('\uFEFF').Trim();
            bool byDelta = header.StartsWith("dt_ms", StringComparison.OrdinalIgnoreCase);
            bool byTime = !byDelta && header.StartsWith("Time", StringComparison.OrdinalIgnoreCase);

            DateTime previous = default(DateTime);

            for (int i = 1; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                var parts = line.Split(',');
                var item = new PlaybackItem();

                if (byDelta)
                {
                    if (parts.Length < 7) continue;

                    long dt;
                    long.TryParse(parts[0].Trim(), out dt);
                    item.DtMs = dt < 0 ? 0 : dt;
                    item.Channel = ParseChannel(parts[1]);
                    item.Id = ParseHex(parts[2]);
                    item.Extended = parts[3].Trim() == "1";
                    item.Remote = parts[4].Trim() == "1";
                    int dlc;
                    int.TryParse(parts[5].Trim(), out dlc);
                    item.Dlc = ClampDlc(dlc);
                    item.Data = ParseData(JoinFrom(parts, 6));
                }
                else if (byTime)
                {
                    if (parts.Length < 7) continue;

                    var stamp = ParseTime(parts[0]);
                    item.DtMs = previous == default(DateTime) || stamp == default(DateTime)
                        ? 0
                        : Math.Max(0, (long)Math.Round((stamp - previous).TotalMilliseconds));
                    if (stamp != default(DateTime)) previous = stamp;

                    item.Channel = ParseChannel(parts[1]);
                    var type = parts[3].Trim();
                    item.Extended = type.Contains("扩展");
                    item.Remote = type.Contains("远程");
                    item.Id = ParseHex(parts[4]);
                    int dlc;
                    int.TryParse(parts[5].Trim(), out dlc);
                    item.Dlc = ClampDlc(dlc);
                    item.Data = ParseData(JoinFrom(parts, 6));
                }
                else
                {
                    // 无表头：按录制格式硬解
                    continue;
                }

                items.Add(item);
            }

            return items;
        }

        private static string JoinFrom(string[] parts, int start)
        {
            if (parts.Length <= start) return string.Empty;
            var text = string.Join(",", parts, start, parts.Length - start);
            return text.Trim().Trim('"');
        }

        private static uint ParseChannel(string text)
        {
            // 文件里的通道是 1 起（CH1/CH2），内部从 0 起
            uint value;
            uint.TryParse(text.Trim(), out value);
            if (value >= 1) value -= 1;
            if (value > 1) value = 1;
            return value;
        }

        private static uint ParseHex(string text)
        {
            uint value;
            var clean = text.Trim().Trim('"');
            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) clean = clean.Substring(2);
            uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            return value;
        }

        private static DateTime ParseTime(string text)
        {
            DateTime stamp;
            if (DateTime.TryParseExact(text.Trim().Trim('"'), "HH:mm:ss.fff", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out stamp))
            {
                return stamp;
            }
            return default(DateTime);
        }

        private static int ClampDlc(int dlc)
        {
            if (dlc < 0) return 0;
            if (dlc > 8) return 8;
            return dlc;
        }

        private static byte[] ParseData(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return new byte[0];

            var tokens = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            var data = new byte[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
            {
                byte value;
                byte.TryParse(tokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
                data[i] = value;
            }
            return data;
        }
    }
}
