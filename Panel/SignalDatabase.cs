using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;

namespace CanStudio.Panel
{
    /// <summary>信号字节序。</summary>
    public enum ByteOrder
    {
        /// <summary>Intel（小端），DBC 中 start_bit 为最低位。</summary>
        Intel,

        /// <summary>Motorola（大端），DBC 中 start_bit 为最高位。</summary>
        Motorola
    }

    /// <summary>一个信号在报文中的定义。</summary>
    public sealed class SignalDef
    {
        public string Name { get; set; } = string.Empty;

        /// <summary>DBC 位编号（Intel 为最低位，Motorola 为最高位）。</summary>
        public int StartBit { get; set; }

        public int Length { get; set; } = 1;

        public ByteOrder Order { get; set; } = ByteOrder.Intel;

        public double Factor { get; set; } = 1;

        public double Offset { get; set; }

        public double Min { get; set; } = double.NaN;

        public double Max { get; set; } = double.NaN;

        /// <summary>原始值到文本的对照（例如 1 => 短按）。</summary>
        public Dictionary<long, string> Values { get; set; } = new Dictionary<long, string>();

        public string Note { get; set; }

        /// <summary>人可读的位描述，如“byte3 bit4-6”。</summary>
        public string BitText
        {
            get
            {
                int firstByte = StartBit / 8 + 1;
                int lastByte = (StartBit + Length - 1) / 8 + 1;
                string text = "byte" + firstByte + " bit" + (StartBit % 8 + 1);
                if (Length > 1) text += "~byte" + lastByte + "/" + ((StartBit + Length - 1) % 8 + 1);
                if (Order == ByteOrder.Motorola) text += "（大端，最高位起）";
                return text;
            }
        }
    }

    /// <summary>一帧报文及其信号集合。</summary>
    public sealed class MessageDef
    {
        public uint Id { get; set; }

        public string IdText { get; set; } = string.Empty;

        public string Name { get; set; } = string.Empty;

        public int Dlc { get; set; } = 8;

        /// <summary>报文周期（毫秒），0 表示未知。</summary>
        public int CycleMs { get; set; }

        public List<SignalDef> Signals { get; set; } = new List<SignalDef>();

        public SignalDef FindSignal(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return null;
            foreach (var signal in Signals)
            {
                if (string.Equals(signal.Name, name, StringComparison.OrdinalIgnoreCase)) return signal;
            }
            return null;
        }
    }

    /// <summary>信号库，可包含多帧报文。</summary>
    public sealed class SignalDatabase
    {
        public string Name { get; set; } = string.Empty;

        public List<MessageDef> Messages { get; set; } = new List<MessageDef>();

        /// <summary>加载时的非致命提示（例如信号还没填位定义）。</summary>
        public List<string> Warnings { get; set; } = new List<string>();

        public int SignalCount
        {
            get
            {
                int total = 0;
                foreach (var message in Messages) total += message.Signals.Count;
                return total;
            }
        }

        public MessageDef FindMessage(uint id)
        {
            foreach (var message in Messages)
            {
                if (message.Id == id) return message;
            }
            return null;
        }

        public bool TryResolve(uint id, string signalName, out MessageDef message, out SignalDef signal)
        {
            message = FindMessage(id);
            signal = message == null ? null : message.FindSignal(signalName);
            return message != null && signal != null;
        }
    }

    /// <summary>读取并校验信号库 JSON。</summary>
    public static class SignalDatabaseLoader
    {
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        };

        public static bool TryLoad(string path, out SignalDatabase db, out string error)
        {
            db = null;
            error = null;

            string text;
            try
            {
                text = File.ReadAllText(path);
            }
            catch (Exception ex)
            {
                error = "无法读取信号库：" + ex.Message;
                return false;
            }

            DbDto dto;
            try
            {
                dto = JsonSerializer.Deserialize<DbDto>(text, Options);
            }
            catch (JsonException ex)
            {
                error = "信号库 JSON 格式错误：" + ex.Message;
                return false;
            }

            if (dto == null) { error = "信号库内容为空"; return false; }
            if (dto.Messages == null || dto.Messages.Count == 0) { error = "信号库中没有任何报文（messages）"; return false; }

            var result = new SignalDatabase { Name = string.IsNullOrWhiteSpace(dto.Name) ? Path.GetFileNameWithoutExtension(path) : dto.Name.Trim() };
            var problems = new List<string>();
            var warnings = new List<string>();
            int messageIndex = 0;

            foreach (var messageDto in dto.Messages)
            {
                messageIndex++;
                string where = "第 " + messageIndex + " 帧报文";

                if (messageDto == null) { problems.Add(where + "为空"); continue; }

                uint id;
                if (!TryParseHex(messageDto.Id, out id))
                {
                    problems.Add(where + "的 id 不是有效的十六进制数");
                    continue;
                }

                if (result.FindMessage(id) != null)
                {
                    problems.Add(where + "的 id 0x" + id.ToString("X") + " 重复");
                    continue;
                }

                int dlc = messageDto.Dlc ?? 8;
                if (dlc < 1 || dlc > 8)
                {
                    problems.Add(where + "的 dlc 只能是 1~8");
                    continue;
                }

                var message = new MessageDef
                {
                    Id = id,
                    IdText = "0x" + id.ToString(id > 0x7FF ? "X8" : "X3"),
                    Dlc = dlc,
                    CycleMs = messageDto.CycleMs ?? 0
                };
                message.Name = string.IsNullOrWhiteSpace(messageDto.Name) ? message.IdText : messageDto.Name.Trim();

                if (messageDto.Signals != null)
                {
                    foreach (var signalDto in messageDto.Signals)
                    {
                        string signalWhere = "报文 " + message.IdText + " 的信号";
                        if (signalDto == null) { problems.Add(signalWhere + "为空"); continue; }
                        if (string.IsNullOrWhiteSpace(signalDto.Name)) { problems.Add(signalWhere + "缺少 name"); continue; }

                        int length = signalDto.Length ?? 1;
                        if (length < 1 || length > 64)
                        {
                            problems.Add(signalWhere + " " + signalDto.Name + " 的 length 只能是 1~64");
                            continue;
                        }

                        int startBit;
                        if (signalDto.StartBit.HasValue)
                        {
                            startBit = signalDto.StartBit.Value;
                        }
                        else if (signalDto.Byte.HasValue && signalDto.Bit.HasValue)
                        {
                            // 协议文档习惯：byte 从 1 开始、bit 从 1 开始（bit1 = LSB）
                            startBit = (signalDto.Byte.Value - 1) * 8 + (signalDto.Bit.Value - 1);
                        }
                        else
                        {
                            // 位定义还没填：跳过该信号，面板上对应按钮会置灰
                            warnings.Add(signalWhere + " " + signalDto.Name + " 还没有填写位定义（start_bit 或 byte + bit），已跳过");
                            continue;
                        }

                        if (startBit < 0 || startBit + length > dlc * 8)
                        {
                            problems.Add(signalWhere + " " + signalDto.Name + " 的位范围超出 " + dlc + " 字节");
                            continue;
                        }

                        if (message.FindSignal(signalDto.Name) != null)
                        {
                            problems.Add(signalWhere + " " + signalDto.Name + " 名称重复");
                            continue;
                        }

                        var signal = new SignalDef
                        {
                            Name = signalDto.Name.Trim(),
                            StartBit = startBit,
                            Length = length,
                            Order = string.Equals(signalDto.ByteOrder, "motorola", StringComparison.OrdinalIgnoreCase) ||
                                    string.Equals(signalDto.ByteOrder, "big", StringComparison.OrdinalIgnoreCase)
                                ? ByteOrder.Motorola
                                : ByteOrder.Intel,
                            Factor = signalDto.Factor ?? 1,
                            Offset = signalDto.Offset ?? 0,
                            Min = signalDto.Min ?? double.NaN,
                            Max = signalDto.Max ?? double.NaN,
                            Note = signalDto.Note
                        };

                        if (signalDto.Values != null)
                        {
                            foreach (var pair in signalDto.Values)
                            {
                                long raw;
                                if (long.TryParse(pair.Key, NumberStyles.Integer, CultureInfo.InvariantCulture, out raw))
                                {
                                    signal.Values[raw] = pair.Value;
                                }
                                else
                                {
                                    problems.Add(signalWhere + " " + signal.Name + " 的 values 键“" + pair.Key + "”不是整数");
                                }
                            }
                        }

                        message.Signals.Add(signal);
                    }
                }

                if (message.Signals.Count == 0)
                {
                    warnings.Add(where + " " + message.IdText + " 没有可用的信号（位定义未填写），已跳过");
                    continue;
                }

                result.Messages.Add(message);
            }

            if (result.Messages.Count == 0)
            {
                problems.Add("信号库里没有任何可用的信号（请填写 start_bit，或 byte + bit）");
            }

            if (problems.Count > 0)
            {
                error = string.Join(Environment.NewLine, problems.ToArray());
                return false;
            }

            result.Warnings = warnings;
            db = result;
            return true;
        }

        public static bool TryParseHex(string text, out uint value)
        {
            value = 0;
            var content = (text ?? string.Empty).Trim();
            if (content.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) content = content.Substring(2);
            if (content.Length == 0) return false;
            return uint.TryParse(content, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        }

        private sealed class DbDto
        {
            public string Name { get; set; }
            public List<MessageDto> Messages { get; set; }
        }

        private sealed class MessageDto
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public int? Dlc { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("cycle_ms")]
            public int? CycleMs { get; set; }

            public List<SignalDto> Signals { get; set; }
        }

        private sealed class SignalDto
        {
            public string Name { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("start_bit")]
            public int? StartBit { get; set; }

            public int? Length { get; set; }
            public int? Byte { get; set; }
            public int? Bit { get; set; }

            [System.Text.Json.Serialization.JsonPropertyName("byte_order")]
            public string ByteOrder { get; set; }

            public double? Factor { get; set; }
            public double? Offset { get; set; }
            public double? Min { get; set; }
            public double? Max { get; set; }
            public Dictionary<string, string> Values { get; set; }
            public string Note { get; set; }
        }
    }
}
