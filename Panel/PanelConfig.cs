using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CanStudio.Panel
{
    /// <summary>控制面板配置文件根节点。</summary>
    public sealed class PanelConfig
    {
        /// <summary>面板名称，显示在页面顶部。</summary>
        public string Name { get; set; }

        /// <summary>默认通道，1 表示 CH1，2 表示 CH2。</summary>
        public int Channel { get; set; } = 1;

        /// <summary>默认是否使用扩展帧；留空则按 ID 自动判断。</summary>
        public bool? Extended { get; set; }

        public List<PanelGroup> Groups { get; set; } = new List<PanelGroup>();
    }

    /// <summary>一个分组，对应界面上的一个 GroupBox。</summary>
    public sealed class PanelGroup
    {
        public string Title { get; set; }

        /// <summary>每行按钮数量，1 到 6。</summary>
        public int Columns { get; set; } = 3;

        public List<PanelItem> Items { get; set; } = new List<PanelItem>();
    }

    /// <summary>一个可点击按钮及其要发送的报文。</summary>
    public sealed class PanelItem
    {
        public string Label { get; set; }

        /// <summary>帧 ID，十六进制字符串，可带 0x 前缀。</summary>
        public string Id { get; set; }

        /// <summary>数据字节，十六进制字符串，空格分隔，最多 8 字节。</summary>
        public string Data { get; set; }

        /// <summary>覆盖默认通道。</summary>
        public int? Channel { get; set; }

        /// <summary>覆盖默认帧格式。</summary>
        public bool? Extended { get; set; }

        /// <summary>鼠标悬停提示，留空则显示帧信息。</summary>
        public string Note { get; set; }

        [JsonIgnore] public uint FrameId { get; set; }
        [JsonIgnore] public byte[] Payload { get; set; }
        [JsonIgnore] public bool IsExtended { get; set; }
        [JsonIgnore] public uint ChannelIndex { get; set; }
    }

    /// <summary>读取并校验控制面板配置。</summary>
    public static class PanelConfigLoader
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static bool TryLoad(string path, out PanelConfig config, out string error)
        {
            config = null;
            error = null;

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                error = "无法读取配置文件：" + ex.Message;
                return false;
            }

            PanelConfig parsed;
            try
            {
                parsed = JsonSerializer.Deserialize<PanelConfig>(text, Options);
            }
            catch (JsonException ex)
            {
                error = "JSON 格式错误：" + ex.Message;
                return false;
            }

            if (parsed == null)
            {
                error = "配置文件内容为空";
                return false;
            }

            if (parsed.Channel < 1 || parsed.Channel > 2)
            {
                error = "顶层 channel 只能是 1 或 2";
                return false;
            }

            if (parsed.Groups == null || parsed.Groups.Count == 0)
            {
                error = "配置中没有任何分组（groups）";
                return false;
            }

            var problems = new List<string>();
            int itemIndex = 0;

            for (int g = 0; g < parsed.Groups.Count; g++)
            {
                var group = parsed.Groups[g];
                if (group == null)
                {
                    problems.Add("第 " + (g + 1) + " 个分组为空");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(group.Title)) group.Title = "分组 " + (g + 1);
                if (group.Columns < 1) group.Columns = 1;
                if (group.Columns > 6) group.Columns = 6;

                if (group.Items == null) group.Items = new List<PanelItem>();

                foreach (var item in group.Items)
                {
                    itemIndex++;
                    var where = "分组“" + group.Title + "”第 " + itemIndex + " 个按钮";

                    if (item == null)
                    {
                        problems.Add(where + " 为空");
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(item.Label)) item.Label = "按钮 " + itemIndex;

                    uint id;
                    if (!TryParseHex(item.Id, out id))
                    {
                        problems.Add(where + " 的 id 不是有效的十六进制数");
                        continue;
                    }

                    bool extended = item.Extended ?? parsed.Extended ?? (id > 0x7FF);
                    if (extended && id > 0x1FFFFFFF)
                    {
                        problems.Add(where + " 的扩展帧 ID 超过 0x1FFFFFFF");
                        continue;
                    }
                    if (!extended && id > 0x7FF)
                    {
                        problems.Add(where + " 的 ID 超过 0x7FF，如需发送 29 位 ID 请设置 \"extended\": true");
                        continue;
                    }

                    byte[] payload;
                    string dataError;
                    if (!TryParseBytes(item.Data, out payload, out dataError))
                    {
                        problems.Add(where + " 的 data " + dataError);
                        continue;
                    }

                    int channel = item.Channel ?? parsed.Channel;
                    if (channel < 1 || channel > 2)
                    {
                        problems.Add(where + " 的 channel 只能是 1 或 2");
                        continue;
                    }

                    item.FrameId = id;
                    item.Payload = payload;
                    item.IsExtended = extended;
                    item.ChannelIndex = (uint)(channel - 1);
                }
            }

            if (problems.Count > 0)
            {
                error = string.Join(Environment.NewLine, problems.ToArray());
                return false;
            }

            config = parsed;
            return true;
        }

        private static bool TryParseHex(string text, out uint value)
        {
            value = 0;
            var content = (text ?? string.Empty).Trim();
            if (content.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) content = content.Substring(2);
            if (content.Length == 0) return false;
            return uint.TryParse(content, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private static bool TryParseBytes(string text, out byte[] bytes, out string error)
        {
            bytes = new byte[0];
            error = null;

            var content = (text ?? string.Empty)
                .Replace(",", " ")
                .Replace("-", " ")
                .Replace("\r", " ")
                .Replace("\n", " ")
                .Trim();

            if (content.Length == 0) return true;

            var parts = content.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 8)
            {
                error = "超过 8 字节（当前 " + parts.Length + " 字节）";
                return false;
            }

            var list = new List<byte>(parts.Length);
            foreach (var part in parts)
            {
                var token = part;
                if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) token = token.Substring(2);

                byte value;
                if (token.Length == 0 || token.Length > 2 ||
                    !byte.TryParse(token, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                {
                    error = "中的“" + part + "”不是两位十六进制";
                    return false;
                }
                list.Add(value);
            }

            bytes = list.ToArray();
            return true;
        }
    }
}
