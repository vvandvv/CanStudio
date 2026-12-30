using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;

namespace CanStudio.Panel
{
    /// <summary>
    /// 把 Vehicle Spy 3 工程（.vs3，本质是 XML）里的**面板**导成本程序的 panel.json。
    /// 每个 Dialog 一页，按钮绑定保持 vs3 里的原始信号名（精确匹配，不做任何改名）。
    /// 信号库不从这里来——信号定义以协议矩阵（signal.json / xml）为准。
    /// </summary>
    public static class Vs3Importer
    {
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        /// <summary>报文 Key 对应的信息：CAN ID + 默认数据字节 + 名称。</summary>
        private sealed class MessageRef
        {
            public string CanId;
            public string Name;
            public string DataText;
        }

        private sealed class ButtonAcc
        {
            public string Label;
            public string CanId;
            public string SignalName;
            public string IdText;
            public string DataText;
            public double X, Y, W = 120, H = 40;
            public double OnValue = 1;
        }

        /// <summary>只导出面板，写到 vs3 同目录的 xxx.panel.json。</summary>
        public static bool ImportPanel(string vs3Path, out string panelPath, out string error)
        {
            panelPath = null;
            error = null;

            var doc = new XmlDocument { XmlResolver = null };
            try
            {
                doc.Load(vs3Path);
            }
            catch (Exception ex)
            {
                error = "vs3 解析失败：" + ex.Message;
                return false;
            }

            var root = doc.DocumentElement;
            if (root == null || !string.Equals(root.Name, "VSpy3", StringComparison.OrdinalIgnoreCase))
            {
                error = "不是 Vehicle Spy 3 工程文件（根节点不是 VSpy3）";
                return false;
            }

            var messages = BuildMessageIndex(root);
            if (messages.Count == 0)
            {
                error = "vs3 里没有找到任何报文定义，无法解析面板绑定";
                return false;
            }

            var pages = new List<Dictionary<string, object>>();
            var dialogs = SafeSelect(root, "Dialogs/Dialog");

            for (int d = 0; d < dialogs.Count; d++)
            {
                var dialog = dialogs[d];
                string caption = ParseText(dialog.SelectSingleNode("Caption"));
                if (caption.Length == 0) caption = "面板 " + (d + 1);

                var buttons = new List<Dictionary<string, object>>();

                foreach (XmlNode control in dialog.ChildNodes)
                {
                    if (control.NodeType != XmlNodeType.Element) continue;

                    var acc = ParseControl(control, messages);
                    if (acc == null) continue;
                    buttons.Add(ToButtonJson(acc));
                }

                if (buttons.Count == 0) continue;

                pages.Add(new Dictionary<string, object>
                {
                    { "name", caption },
                    { "buttons", buttons }
                });
            }

            if (pages.Count == 0)
            {
                error = "vs3 里没有找到任何可导入的面板按钮";
                return false;
            }

            var panelDoc = new Dictionary<string, object>
            {
                { "name", Path.GetFileNameWithoutExtension(vs3Path) + " 面板" },
                { "channel", 1 },
                { "grid", new Dictionary<string, object> { { "show", false }, { "snap", false }, { "step", 20 } } },
                { "pages", pages }
            };

            string text = JsonSerializer.Serialize(panelDoc, JsonOptions);

            string dir = Path.GetDirectoryName(Path.GetFullPath(vs3Path));
            string baseName = Path.GetFileNameWithoutExtension(vs3Path);
            string target = Path.Combine(dir, baseName + ".panel.json");

            if (!TryWrite(target, text, out panelPath))
            {
                // vs3 所在目录不可写（比如只读位置）时退到程序目录
                TryWrite(Path.Combine(AppContext.BaseDirectory, baseName + ".panel.json"), text, out panelPath);
            }

            return true;
        }

        /// <summary>建 Key → 报文索引（TxMsg 的 Key、MsgSig 的 Key 都可能被面板引用）。</summary>
        private static Dictionary<string, MessageRef> BuildMessageIndex(XmlNode root)
        {
            var index = new Dictionary<string, MessageRef>(StringComparer.OrdinalIgnoreCase);

            foreach (XmlNode tx in SafeSelect(root, "TxMsgs/TxMsg"))
            {
                var msgSig = tx.SelectSingleNode("TxMsgProperties/MsgSig");
                if (msgSig == null) continue;

                var reference = BuildMessageRef(msgSig);
                if (reference == null) continue;

                string key = ParseText(tx.SelectSingleNode("Key"));
                if (key.Length == 0) key = ParseText(msgSig.SelectSingleNode("Key"));
                if (key.Length > 0 && !index.ContainsKey(key)) index[key] = reference;
            }

            foreach (string path in new[] { "MsgSigs/MsgSig", "DBMsgSigs/DBMsgSig" })
            {
                foreach (XmlNode msgSig in SafeSelect(root, path))
                {
                    var reference = BuildMessageRef(msgSig);
                    if (reference == null) continue;

                    string key = ParseText(msgSig.SelectSingleNode("Key"));
                    if (key.Length > 0 && !index.ContainsKey(key)) index[key] = reference;
                }
            }

            return index;
        }

        private static MessageRef BuildMessageRef(XmlNode msgSig)
        {
            string id = NormalizeId(ParseText(msgSig.SelectSingleNode("ByteString0")));
            if (id.Length == 0) return null;

            return new MessageRef
            {
                CanId = id,
                Name = ParseText(msgSig.SelectSingleNode("Description")),
                DataText = ReadDefaultData(msgSig)
            };
        }

        /// <summary>报文默认数据：ByteString1..8，驱动里第 8 字节写成 "L,FF" 时只取后面那半。</summary>
        private static string ReadDefaultData(XmlNode owner)
        {
            var parts = new List<string>();

            for (int i = 1; i <= 8; i++)
            {
                string text = ParseText(owner.SelectSingleNode("ByteString" + i));
                if (text.Length == 0) continue;

                var tokens = text.Split(',');
                string last = tokens[tokens.Length - 1].Trim();

                byte value;
                if (byte.TryParse(last, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value))
                {
                    parts.Add(value.ToString("X2"));
                }
            }

            return string.Join(" ", parts);
        }

        /// <summary>解析一个面板控件：OnOffButton 绑信号，TxButton 发固定帧。</summary>
        private static ButtonAcc ParseControl(XmlNode control, Dictionary<string, MessageRef> messages)
        {
            string type = control.Name;
            if (type != "OnOffButton" && type != "TxButton" && type != "FblockButton") return null;

            double w = ParseDouble(control.SelectSingleNode("Width"), 0);
            double h = ParseDouble(control.SelectSingleNode("Height"), 0);
            if (w < 8 || h < 8) return null;

            var acc = new ButtonAcc
            {
                X = ParseDouble(control.SelectSingleNode("Left"), 0),
                Y = ParseDouble(control.SelectSingleNode("Top"), 0),
                W = w,
                H = h
            };

            if (type == "OnOffButton")
            {
                string spec = ParseText(control.SelectSingleNode("SignalSpec/SetValueKey"));
                if (spec.Length == 0) spec = ParseText(control.SelectSingleNode("SignalSpec/Equation"));

                string canId;
                string signal;
                if (!TryResolveSpec(spec, messages, out canId, out signal)) return null;

                acc.CanId = canId;
                acc.SignalName = signal;
                acc.OnValue = ParseDouble(control.SelectSingleNode("Value"), 1);

                string onText = ParseText(control.SelectSingleNode("OnText"));
                acc.Label = onText.Length > 0 ? onText : signal;
                return acc;
            }

            // TxButton / FblockButton：直接发一帧默认数据
            string dataKey = ParseText(control.SelectSingleNode("DataKey"));
            MessageRef message;
            if (dataKey.Length == 0 || !messages.TryGetValue(dataKey, out message)) return null;

            acc.IdText = message.CanId;
            acc.DataText = message.DataText;

            string caption = ParseText(control.SelectSingleNode("Caption"));
            if (caption.Length == 0) caption = message.Name;
            if (caption.Length == 0) caption = message.CanId;
            acc.Label = caption;

            return acc;
        }

        /// <summary>`{名字 (Value) :out529-sig2-0}` → 报文 ID + 信号名（信号名保持原文，精确匹配）。</summary>
        private static bool TryResolveSpec(string spec, Dictionary<string, MessageRef> messages,
            out string canId, out string signalName)
        {
            canId = null;
            signalName = null;
            if (string.IsNullOrWhiteSpace(spec)) return false;

            int colon = spec.LastIndexOf(':');
            if (colon < 0) return false;

            int close = spec.IndexOf('}', colon);
            string body = close > colon ? spec.Substring(colon + 1, close - colon - 1) : spec.Substring(colon + 1);

            // 引用格式：<报文Key>-<信号Key>-<序号>；信号名以花括号里的显示名为准
            var pieces = body.Trim().Split('-');
            if (pieces.Length < 2) return false;

            MessageRef message;
            if (!messages.TryGetValue(pieces[0].Trim(), out message)) return false;

            canId = message.CanId;

            int brace = spec.IndexOf('{');
            if (brace >= 0 && brace < colon)
            {
                string inside = spec.Substring(brace + 1, colon - brace - 1).Trim();
                int paren = inside.IndexOf('(');
                if (paren > 0) inside = inside.Substring(0, paren).Trim();
                if (inside.Length > 0) signalName = inside;
            }

            return signalName != null;
        }

        private static Dictionary<string, object> ToButtonJson(ButtonAcc acc)
        {
            var button = new Dictionary<string, object>
            {
                { "label", acc.Label },
                { "type", "button" },
                { "x", acc.X },
                { "y", acc.Y },
                { "w", acc.W },
                { "h", acc.H }
            };

            if (!string.IsNullOrWhiteSpace(acc.CanId) && !string.IsNullOrWhiteSpace(acc.SignalName))
            {
                button["binding"] = new Dictionary<string, object>
                {
                    { "can_id", "0x" + acc.CanId },
                    { "signal", acc.SignalName }
                };
                button["props"] = new Dictionary<string, object>
                {
                    { "mode", "hold" },
                    { "action", "signal" },
                    { "on_value", acc.OnValue },
                    { "off_value", 0 }
                };
            }
            else
            {
                button["id"] = "0x" + (acc.IdText ?? string.Empty);
                button["data"] = acc.DataText ?? string.Empty;
            }

            return button;
        }

        private static bool TryWrite(string path, string text, out string written)
        {
            written = path;
            try
            {
                File.WriteAllText(path, text, new UTF8Encoding(false));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static List<XmlNode> SafeSelect(XmlNode parent, string path)
        {
            var list = new List<XmlNode>();
            if (parent == null) return list;

            var nodes = parent.SelectNodes(path);
            if (nodes == null) return list;

            foreach (XmlNode node in nodes) list.Add(node);
            return list;
        }

        private static string ParseText(XmlNode node)
        {
            return node == null ? string.Empty : (node.InnerText ?? string.Empty).Trim();
        }

        private static double ParseDouble(XmlNode node, double fallback)
        {
            double value;
            return double.TryParse(ParseText(node), NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : fallback;
        }

        /// <summary>vs3 的 ID 是带前导 0 的十六进制串，这里去掉前导 0。</summary>
        private static string NormalizeId(string text)
        {
            var clean = (text ?? string.Empty).Trim();
            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) clean = clean.Substring(2);

            uint value;
            if (!uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)) return string.Empty;

            return value.ToString("X");
        }
    }
}
