using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CanStudio.Panel
{
    /// <summary>按钮的触发方式。</summary>
    public enum PanelButtonMode
    {
        /// <summary>按住为 1，松开为 0。</summary>
        Hold,

        /// <summary>点击翻转。</summary>
        Toggle
    }

    /// <summary>画布网格设置（vSpy 风格面板）。</summary>
    public sealed class PanelGrid
    {
        public bool Show { get; set; } = true;

        public bool Snap { get; set; } = true;

        public int Step { get; set; } = 20;
    }

    /// <summary>控制面板配置文件根节点。</summary>
    public sealed class PanelConfig
    {
        /// <summary>兼容 vSpy 的 panel 字段，也可写 name。</summary>
        public string Name { get; set; }

        /// <summary>默认通道，1 表示 CH1，2 表示 CH2。</summary>
        public int Channel { get; set; } = 1;

        /// <summary>默认是否使用扩展帧；留空则按 ID 自动判断。</summary>
        public bool? Extended { get; set; }

        /// <summary>绝对坐标画布（vSpy 风格）网格设置。</summary>
        public PanelGrid Grid { get; set; }

        /// <summary>绝对坐标画布按钮；非空时按画布渲染，忽略 groups。</summary>
        public List<PanelItem> Buttons { get; set; }

        /// <summary>分页按钮（vs3 的多个 Dialog）；非空时按页签渲染，忽略 buttons / groups。</summary>
        public List<PanelPage> Pages { get; set; }

        /// <summary>分组式布局（兼容旧配置）。</summary>
        public List<PanelGroup> Groups { get; set; } = new List<PanelGroup>();

        /// <summary>是否有分页内容。</summary>
        [JsonIgnore]
        public bool HasPages
        {
            get { return Pages != null && Pages.Count > 0; }
        }

        /// <summary>是否画布（绝对坐标）模式。</summary>
        [JsonIgnore]
        public bool IsCanvas
        {
            get { return HasPages || (Buttons != null && Buttons.Count > 0); }
        }
    }

    /// <summary>一个分组，对应界面上的一个 GroupBox。</summary>
    public sealed class PanelGroup
    {
        public string Title { get; set; }

        /// <summary>每行按钮数量，1 到 6。</summary>
        public int Columns { get; set; } = 3;

        public List<PanelItem> Items { get; set; } = new List<PanelItem>();
    }

    /// <summary>面板的一页（vs3 的一个 Dialog），页内按钮用绝对坐标排布。</summary>
    public sealed class PanelPage
    {
        public string Name { get; set; }

        public List<PanelItem> Buttons { get; set; } = new List<PanelItem>();
    }

    /// <summary>按钮绑定的报文与信号（vSpy 的 binding 节点）。</summary>
    public sealed class PanelBindingDef
    {
        [JsonPropertyName("can_id")]
        public string CanId { get; set; }

        [JsonPropertyName("signal")]
        public string Signal { get; set; }
    }

    /// <summary>按钮行为参数（vSpy 的 props 节点）。</summary>
    public sealed class PanelPropsDef
    {
        [JsonPropertyName("mode")]
        public string Mode { get; set; }

        [JsonPropertyName("action")]
        public string Action { get; set; }

        [JsonPropertyName("on_value")]
        public double? OnValue { get; set; }

        [JsonPropertyName("off_value")]
        public double? OffValue { get; set; }
    }

    /// <summary>一个可点击按钮及其要发送的报文 / 信号。</summary>
    public sealed class PanelItem
    {
        // ---------- 公共 ----------

        public string Label { get; set; }

        /// <summary>画布模式下按钮名称（vSpy 的 name）。</summary>
        public string Name { get; set; }

        /// <summary>元素类型，目前只支持 button。</summary>
        public string Type { get; set; }

        /// <summary>鼠标悬停提示，留空则显示帧/信号信息。</summary>
        public string Note { get; set; }

        // ---------- 画布布局（vSpy） ----------

        public double X { get; set; }

        public double Y { get; set; }

        public double W { get; set; } = 120;

        public double H { get; set; } = 40;

        /// <summary>触发方式：hold / toggle。</summary>
        public PanelButtonMode Mode { get; set; } = PanelButtonMode.Hold;

        /// <summary>按下（或翻转打开）时写入的物理值。</summary>
        public double OnValue { get; set; } = 1;

        /// <summary>松开（或翻转关闭）时写入的物理值。</summary>
        public double OffValue { get; set; }

        /// <summary>绑定：报文 ID 文本。</summary>
        public string CanIdText { get; set; }

        /// <summary>绑定：信号名称。</summary>
        public string SignalName { get; set; }

        /// <summary>vSpy 的 binding 节点。</summary>
        public PanelBindingDef Binding { get; set; }

        /// <summary>vSpy 的 props 节点。</summary>
        public PanelPropsDef Props { get; set; }

        // ---------- 旧分组格式（直接给字节） ----------

        /// <summary>帧 ID，十六进制字符串，可带 0x 前缀。</summary>
        public string Id { get; set; }

        /// <summary>数据字节，十六进制字符串，空格分隔，最多 8 字节。</summary>
        public string Data { get; set; }

        /// <summary>覆盖默认通道。</summary>
        public int? Channel { get; set; }

        /// <summary>覆盖默认帧格式。</summary>
        public bool? Extended { get; set; }

        // ---------- 解析结果 ----------

        [JsonIgnore] public uint FrameId { get; set; }

        [JsonIgnore] public byte[] Payload { get; set; }

        [JsonIgnore] public bool IsExtended { get; set; }

        [JsonIgnore] public uint ChannelIndex { get; set; }

        /// <summary>信号库中对应的报文。</summary>
        [JsonIgnore] public MessageDef TargetMessage { get; set; }

        /// <summary>信号库中对应的信号。</summary>
        [JsonIgnore] public SignalDef TargetSignal { get; set; }

        /// <summary>翻转按钮的当前状态（true 表示已打开）。</summary>
        [JsonIgnore] public bool ToggleOn { get; set; }

        /// <summary>是否可以直接发送（信号已解析或为旧格式的固定字节）。</summary>
        [JsonIgnore]
        public bool IsResolved
        {
            get { return TargetSignal != null || (Payload != null && !string.IsNullOrEmpty(Id)); }
        }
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

            var problems = new List<string>();

            if (parsed.Pages != null && parsed.Pages.Count > 0)
            {
                // 分页面板：逐页校验，同时把所有按钮摊平到 Buttons，复用人手一份的信号解析与周期逻辑
                parsed.Buttons = new List<PanelItem>();

                for (int p = 0; p < parsed.Pages.Count; p++)
                {
                    var page = parsed.Pages[p];
                    if (page == null) { problems.Add("第 " + (p + 1) + " 页为空"); continue; }
                    if (string.IsNullOrWhiteSpace(page.Name)) page.Name = "页面 " + (p + 1);
                    if (page.Buttons == null) page.Buttons = new List<PanelItem>();

                    ValidateButtonList(parsed, page.Buttons, "第 " + (p + 1) + " 页（" + page.Name + "）", problems);
                    parsed.Buttons.AddRange(page.Buttons);
                }

                if (parsed.Buttons.Count == 0) problems.Add("分页面板里没有任何按钮");
            }
            else if (parsed.Buttons != null && parsed.Buttons.Count > 0)
            {
                ValidateCanvas(parsed, problems);
            }
            else
            {
                ValidateGroups(parsed, problems);
            }

            if (problems.Count > 0)
            {
                error = string.Join(Environment.NewLine, problems.ToArray());
                return false;
            }

            if (string.IsNullOrWhiteSpace(parsed.Name)) parsed.Name = Path.GetFileNameWithoutExtension(path);
            if (parsed.Grid == null) parsed.Grid = new PanelGrid();
            if (parsed.Grid.Step <= 0) parsed.Grid.Step = 20;

            config = parsed;
            return true;
        }

        /// <summary>画布模式（vSpy 风格 buttons 数组）。</summary>
        private static void ValidateCanvas(PanelConfig parsed, List<string> problems)
        {
            ValidateButtonList(parsed, parsed.Buttons, string.Empty, problems);
        }

        /// <summary>校验一组绝对坐标按钮（画布或分页共用）。</summary>
        private static void ValidateButtonList(PanelConfig parsed, List<PanelItem> buttons, string prefix, List<string> problems)
        {
            for (int i = 0; i < buttons.Count; i++)
            {
                var item = buttons[i];
                string where = prefix + "第 " + (i + 1) + " 个按钮";

                if (item == null) { problems.Add(where + "为空"); continue; }

                if (!string.IsNullOrWhiteSpace(item.Type) &&
                    !string.Equals(item.Type, "button", StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add(where + "的类型“" + item.Type + "”暂不支持（目前只支持 button）");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(item.Label)) item.Label = string.IsNullOrWhiteSpace(item.Name) ? where : item.Name;

                // 旧式固定字节按钮：只给 id + data（vs3 的 TxButton 就生成这种）
                if (string.IsNullOrWhiteSpace(item.CanIdText) && !string.IsNullOrWhiteSpace(item.Id))
                {
                    uint legacyId;
                    if (!TryParseHex(item.Id, out legacyId))
                    {
                        problems.Add(where + "（" + item.Label + "）的 id 不是有效的十六进制数");
                        continue;
                    }

                    byte[] legacyPayload;
                    string legacyError;
                    if (!TryParseBytes(item.Data, out legacyPayload, out legacyError))
                    {
                        problems.Add(where + "（" + item.Label + "）的 data " + legacyError);
                        continue;
                    }

                    bool legacyExtended = item.Extended ?? parsed.Extended ?? (legacyId > 0x7FF);
                    if (legacyExtended && legacyId > 0x1FFFFFFF)
                    {
                        problems.Add(where + "（" + item.Label + "）的扩展帧 ID 超过 0x1FFFFFFF");
                        continue;
                    }

                    if (item.W <= 0) item.W = 120;
                    if (item.H <= 0) item.H = 40;

                    item.FrameId = legacyId;
                    item.Payload = legacyPayload;
                    item.IsExtended = legacyExtended;
                    item.ChannelIndex = (uint)((item.Channel ?? parsed.Channel) - 1);
                    continue;
                }

                // vSpy 的 binding / props 是嵌套节点，先摊平到运行时字段
                if (item.Binding != null)
                {
                    if (!string.IsNullOrWhiteSpace(item.Binding.CanId)) item.CanIdText = item.Binding.CanId;
                    if (!string.IsNullOrWhiteSpace(item.Binding.Signal)) item.SignalName = item.Binding.Signal;
                }

                if (item.Props != null)
                {
                    if (!string.IsNullOrWhiteSpace(item.Props.Action) &&
                        !string.Equals(item.Props.Action, "signal", StringComparison.OrdinalIgnoreCase))
                    {
                        problems.Add(where + "（" + item.Label + "）的 action“" + item.Props.Action + "”暂不支持（目前只支持 signal）");
                        continue;
                    }

                    if (!string.IsNullOrWhiteSpace(item.Props.Mode) &&
                        string.Equals(item.Props.Mode, "toggle", StringComparison.OrdinalIgnoreCase))
                    {
                        item.Mode = PanelButtonMode.Toggle;
                    }

                    if (item.Props.OnValue.HasValue) item.OnValue = item.Props.OnValue.Value;
                    if (item.Props.OffValue.HasValue) item.OffValue = item.Props.OffValue.Value;
                }

                uint id;
                if (!TryParseHex(item.CanIdText, out id))
                {
                    problems.Add(where + "（" + item.Label + "）的 binding.can_id 不是有效的十六进制数");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(item.SignalName))
                {
                    problems.Add(where + "（" + item.Label + "）的 binding.signal 为空");
                    continue;
                }

                bool extended = item.Extended ?? parsed.Extended ?? (id > 0x7FF);
                if (extended && id > 0x1FFFFFFF)
                {
                    problems.Add(where + "（" + item.Label + "）的扩展帧 ID 超过 0x1FFFFFFF");
                    continue;
                }

                if (item.W <= 0) item.W = 120;
                if (item.H <= 0) item.H = 40;

                item.FrameId = id;
                item.CanIdText = "0x" + id.ToString(id > 0x7FF ? "X8" : "X3");
                item.IsExtended = extended;
                item.ChannelIndex = (uint)((item.Channel ?? parsed.Channel) - 1);
            }
        }

        /// <summary>旧的分组布局（items 里直接写帧字节）。</summary>
        private static void ValidateGroups(PanelConfig parsed, List<string> problems)
        {
            if (parsed.Groups == null || parsed.Groups.Count == 0)
            {
                problems.Add("配置中既没有 buttons（画布按钮），也没有 groups（分组）");
                return;
            }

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
        }

        private static bool TryParseHex(string text, out uint value)
        {
            return SignalDatabaseLoader.TryParseHex(text, out value);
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
