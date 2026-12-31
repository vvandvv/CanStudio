using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Xml;

namespace CanStudio.Can
{
    /// <summary>一个标定参数（协议里的一个 DID），对应标定表 XML 里的一行。</summary>
    public sealed class CalibrationParam : INotifyPropertyChanged
    {
        private string _currentText = "—";
        private string _writableValue;
        private string _status;

        public string Group { get; set; }

        public ushort Did { get; set; }

        public string Name { get; set; }

        public string Description { get; set; }

        public string DataType { get; set; }

        public string DefaultValue { get; set; }

        public string Min { get; set; }

        public string Max { get; set; }

        /// <summary>DID 的十六进制显示（FE7B）。</summary>
        public string DidText
        {
            get { return Did.ToString("X4"); }
        }

        /// <summary>最近一次读到的值，十六进制字节，如 “01 02”。</summary>
        public string CurrentText
        {
            get { return _currentText; }
            set { if (_currentText == value) return; _currentText = value; OnPropertyChanged("CurrentText"); }
        }

        /// <summary>写入时用这一列；留空则沿用当前值。</summary>
        public string WritableValue
        {
            get { return _writableValue; }
            set { if (_writableValue == value) return; _writableValue = value; OnPropertyChanged("WritableValue"); }
        }

        public string Status
        {
            get { return _status; }
            set { if (_status == value) return; _status = value; OnPropertyChanged("Status"); }
        }

        /// <summary>最近一次读到的原始数据。</summary>
        public byte[] Raw { get; set; }

        public event PropertyChangedEventHandler PropertyChanged;

        private void OnPropertyChanged(string name)
        {
            var handler = PropertyChanged;
            if (handler != null) handler(this, new PropertyChangedEventArgs(name));
        }

        public void SetCurrent(byte[] data)
        {
            Raw = data;
            CurrentText = data == null || data.Length == 0 ? "—" : CalibrationValue.Hex(data);
        }
    }

    /// <summary>标定表 XML（calibration.xml）的读取，以及值文本与字节的互转。</summary>
    public static class CalibrationValue
    {
        /// <summary>
        /// 读取标定表：Project/Group/Parameter（DID、ParameterName、Description、DataType、Value…）。
        /// </summary>
        public static bool TryLoadTable(string path, out List<CalibrationParam> list, out string error)
        {
            list = new List<CalibrationParam>();
            error = null;

            var doc = new XmlDocument { XmlResolver = null };
            try
            {
                doc.Load(path);
            }
            catch (Exception ex)
            {
                error = "读取标定表失败：" + ex.Message;
                return false;
            }

            var root = doc.DocumentElement;
            if (root == null) { error = "标定表内容为空"; return false; }

            foreach (XmlNode groupNode in root.ChildNodes)
            {
                if (groupNode.NodeType != XmlNodeType.Element) continue;

                string groupName = Attribute(groupNode, "Name");
                if (groupName.Length == 0) groupName = groupNode.Name;

                foreach (XmlNode node in groupNode.ChildNodes)
                {
                    if (node.NodeType != XmlNodeType.Element) continue;

                    string didText = Attribute(node, "DID");
                    if (didText.Length == 0) continue;

                    ushort did;
                    if (!TryParseDid(didText, out did)) continue;

                    string name = Attribute(node, "ParameterName");
                    if (name.Length == 0) name = Attribute(node, "Name");

                    list.Add(new CalibrationParam
                    {
                        Group = groupName,
                        Did = did,
                        Name = name,
                        Description = Attribute(node, "Description"),
                        DataType = Attribute(node, "DataType"),
                        DefaultValue = Attribute(node, "Value"),
                        Min = Attribute(node, "Min"),
                        Max = Attribute(node, "Max")
                    });
                }
            }

            if (list.Count == 0)
            {
                error = "标定表里没有找到任何 Parameter 节点";
                return false;
            }

            return true;
        }

        /// <summary>把用户输入的值文本转成字节：支持十进制、0x 十六进制、竖线分隔的字节表、空格分隔的十六进制。</summary>
        public static bool TryParseValue(string text, string dataType, out byte[] data, out string error)
        {
            data = null;
            error = null;

            string value = (text ?? string.Empty).Trim();
            if (value.Length == 0) { error = "写入值为空"; return false; }

            // 竖线分隔：0|1 或 0|0|0…（UUID 这类数组）
            if (value.IndexOf('|') >= 0)
            {
                var parts = value.Split('|');
                var bytes = new List<byte>();
                foreach (var part in parts)
                {
                    byte b;
                    if (!TryParseNumber(part.Trim(), out b))
                    {
                        error = "无法解析字节“" + part.Trim() + "”";
                        return false;
                    }
                    bytes.Add(b);
                }
                data = bytes.ToArray();
                return true;
            }

            // 空格分隔的十六进制字节串：01 02 03
            if (value.IndexOf(' ') >= 0)
            {
                var tokens = value.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                var bytes = new byte[tokens.Length];
                for (int i = 0; i < tokens.Length; i++)
                {
                    byte b;
                    if (!byte.TryParse(tokens[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b))
                    {
                        error = "无法解析字节“" + tokens[i] + "”";
                        return false;
                    }
                    bytes[i] = b;
                }
                data = bytes;
                return true;
            }

            ulong number;
            if (!TryParseNumber64(value, out number))
            {
                error = "无法解析数值“" + value + "”";
                return false;
            }

            int width = WidthOf(dataType);
            data = new byte[width];
            for (int i = 0; i < width; i++)
            {
                data[width - 1 - i] = (byte)((number >> (8 * i)) & 0xFF);
            }

            return true;
        }

        public static string Hex(byte[] data)
        {
            if (data == null || data.Length == 0) return string.Empty;
            var parts = new string[data.Length];
            for (int i = 0; i < data.Length; i++) parts[i] = data[i].ToString("X2");
            return string.Join(" ", parts);
        }

        /// <summary>按类型给出字节宽度：uint8=1、uint16=2、uint32=4，其它按 1。</summary>
        private static int WidthOf(string dataType)
        {
            string type = (dataType ?? string.Empty).Trim().ToLowerInvariant();
            if (type == "uint16" || type == "int16") return 2;
            if (type == "uint32" || type == "int32" || type == "uint") return 4;
            return 1;
        }

        private static bool TryParseDid(string text, out ushort did)
        {
            did = 0;
            string value = text.Trim();
            if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value.Substring(2);
            return ushort.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out did);
        }

        private static bool TryParseNumber(string text, out byte value)
        {
            ulong number;
            if (!TryParseNumber64(text, out number)) { value = 0; return false; }
            if (number > 255) { value = 0; return false; }
            value = (byte)number;
            return true;
        }

        private static bool TryParseNumber64(string text, out ulong value)
        {
            string token = (text ?? string.Empty).Trim();
            if (token.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            {
                return ulong.TryParse(token.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
            }
            return ulong.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }

        private static string Attribute(XmlNode node, string name)
        {
            var attribute = node.Attributes == null ? null : node.Attributes[name];
            return attribute == null ? string.Empty : attribute.Value.Trim();
        }
    }
}
