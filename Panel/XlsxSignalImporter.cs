using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Xml;

namespace CanStudio.Panel
{
    /// <summary>
    /// 把协议矩阵 Excel（.xlsx）转成本程序的 signal.json。
    /// 只取名称以“报文”结尾的工作表（中控发送报文 + 中控接收报文），两张表合并成一个信号库。
    /// 列顺序按协议模板固定：A=报文名、C=报文标识符、F=周期、G=报文长度、
    /// H=信号名、I=信号描述、K=起始位（0-63）、N=信号长度、P=精度、Q=偏移量、AA=信号值描述。
    /// </summary>
    public static class XlsxSignalImporter
    {
        private const int ColMessageName = 0;   // A
        private const int ColMessageId = 2;     // C
        private const int ColCycle = 5;         // F
        private const int ColDlc = 6;           // G
        private const int ColSignalName = 7;    // H
        private const int ColSignalDesc = 8;    // I
        private const int ColStartBit = 10;     // K
        private const int ColLength = 13;       // N
        private const int ColFactor = 15;       // P
        private const int ColOffset = 16;       // Q
        private const int ColValues = 26;       // AA

        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private sealed class SheetRef
        {
            public string Name;
            public string Path;
        }

        private sealed class MessageAcc
        {
            public uint Id;
            public string Name;
            public int Dlc = 8;
            public int CycleMs;
            public readonly List<Dictionary<string, object>> Signals = new List<Dictionary<string, object>>();
            private readonly Dictionary<string, int> _nameCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            /// <summary>协议表里同一帧会复用同名信号（不同位），加 #2 后缀去重。</summary>
            public string MakeUniqueName(string name)
            {
                int count;
                if (!_nameCounts.TryGetValue(name, out count))
                {
                    _nameCounts[name] = 1;
                    return name;
                }

                count++;
                _nameCounts[name] = count;
                return name + "#" + count;
            }
        }

        public static bool IsProtocolWorkbook(string path)
        {
            var extension = Path.GetExtension(path ?? string.Empty);
            return string.Equals(extension, ".xlsx", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(extension, ".xlsm", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>转换并写盘，jsonPath 是生成的 xxx.signals.json。</summary>
        public static bool Import(string xlsxPath, out string jsonPath, out string error)
        {
            jsonPath = null;
            error = null;

            string text;

            try
            {
                using (var archive = ZipFile.OpenRead(xlsxPath))
                {
                    var shared = ReadSharedStrings(archive);
                    var sheets = ReadSheets(archive);

                    var order = new List<uint>();
                    var messages = new Dictionary<uint, MessageAcc>();
                    var notes = new List<string>();
                    int messageCount = 0;

                    foreach (var sheet in sheets)
                    {
                        // 只处理“中控发送报文 / 中控接收报文”这类报文表
                        if (!sheet.Name.EndsWith("报文", StringComparison.Ordinal)) continue;

                        var rows = ReadRows(archive, sheet.Path, shared);
                        int header = FindHeaderRow(rows);
                        if (header < 0) continue;

                        if (!CellContains(rows[header], ColSignalName, "signal name") ||
                            !CellContains(rows[header], ColStartBit, "start bit"))
                        {
                            error = "工作表“" + sheet.Name + "”的列顺序不是协议矩阵模板（H 列应为信号名、K 列应为起始位）";
                            return false;
                        }

                        MessageAcc current = null;

                        for (int r = header + 1; r < rows.Count; r++)
                        {
                            var row = rows[r];

                            string messageName = Cell(row, ColMessageName).Trim();
                            if (messageName.Length > 0)
                            {
                                uint id;
                                if (!TryParseId(Cell(row, ColMessageId), out id))
                                {
                                    // 说明行 / 备注行：ID 读不出来就结束当前报文
                                    current = null;
                                    continue;
                                }

                                if (!messages.TryGetValue(id, out current))
                                {
                                    current = new MessageAcc { Id = id, Name = messageName };
                                    messages[id] = current;
                                    order.Add(id);
                                    messageCount++;
                                }
                                else if (string.IsNullOrEmpty(current.Name))
                                {
                                    current.Name = messageName;
                                }

                                double? dlcValue = NumOrNull(Cell(row, ColDlc));
                                if (dlcValue.HasValue && dlcValue.Value >= 1 && dlcValue.Value <= 8)
                                {
                                    current.Dlc = (int)dlcValue.Value;
                                }

                                double? cycleValue = NumOrNull(Cell(row, ColCycle));
                                if (cycleValue.HasValue && cycleValue.Value > 0 && current.CycleMs == 0)
                                {
                                    current.CycleMs = (int)cycleValue.Value;
                                }

                                continue;
                            }

                            string signalName = Cell(row, ColSignalName).Trim();
                            if (signalName.Length == 0 || current == null) continue;

                            double? startValue = NumOrNull(Cell(row, ColStartBit));
                            double? lengthValue = NumOrNull(Cell(row, ColLength));

                            if (!startValue.HasValue || startValue.Value < 0 || startValue.Value > 63)
                            {
                                notes.Add(sheet.Name + " / " + current.Name + " / " + signalName + "：起始位缺失或越界，已跳过");
                                continue;
                            }

                            if (!lengthValue.HasValue || lengthValue.Value < 1 || lengthValue.Value > 64)
                            {
                                notes.Add(sheet.Name + " / " + current.Name + " / " + signalName + "：信号长度非法，已跳过");
                                continue;
                            }

                            int startBit = (int)startValue.Value;
                            int length = (int)lengthValue.Value;

                            int needed = (startBit + length + 7) / 8;
                            if (needed > 8)
                            {
                                notes.Add(sheet.Name + " / " + current.Name + " / " + signalName + "：位范围超出一帧 8 字节，已跳过");
                                continue;
                            }

                            if (needed > current.Dlc) current.Dlc = needed;

                            var signal = new Dictionary<string, object>
                            {
                                { "name", current.MakeUniqueName(signalName) },
                                { "start_bit", startBit },
                                { "length", length }
                            };

                            double? factor = NumOrNull(Cell(row, ColFactor));
                            if (factor.HasValue && Math.Abs(factor.Value - 1) > 1e-12) signal["factor"] = factor.Value;

                            double? offset = NumOrNull(Cell(row, ColOffset));
                            if (offset.HasValue && Math.Abs(offset.Value) > 1e-12) signal["offset"] = offset.Value;

                            string description = Cell(row, ColSignalDesc).Trim();
                            if (description.Length > 0) signal["note"] = description;

                            var values = ParseValues(Cell(row, ColValues));
                            if (values.Count > 0) signal["values"] = values;

                            current.Signals.Add(signal);
                        }
                    }

                    if (messageCount == 0)
                    {
                        error = "没有找到报文表（工作表名应以“报文”结尾），或表里没有可解析的报文";
                        return false;
                    }

                    var output = new List<Dictionary<string, object>>();
                    int signalCount = 0;

                    foreach (var id in order)
                    {
                        var message = messages[id];
                        if (message.Signals.Count == 0) continue;

                        signalCount += message.Signals.Count;

                        var item = new Dictionary<string, object>
                        {
                            { "id", "0x" + id.ToString("X") },
                            { "name", string.IsNullOrEmpty(message.Name) ? "0x" + id.ToString("X") : message.Name },
                            { "dlc", message.Dlc }
                        };

                        if (message.CycleMs > 0) item["cycle_ms"] = message.CycleMs;
                        item["signals"] = message.Signals;
                        output.Add(item);
                    }

                    if (output.Count == 0)
                    {
                        error = "报文表里没有任何带位定义的信号";
                        return false;
                    }

                    var document = new Dictionary<string, object>
                    {
                        { "name", Path.GetFileNameWithoutExtension(xlsxPath) },
                        { "messages", output }
                    };

                    text = JsonSerializer.Serialize(document, JsonOptions);
                }
            }
            catch (Exception ex)
            {
                error = "xlsx 解析失败：" + ex.Message;
                return false;
            }

            string folder = Path.GetDirectoryName(Path.GetFullPath(xlsxPath));
            string baseName = Path.GetFileNameWithoutExtension(xlsxPath);
            string target = Path.Combine(folder, baseName + ".signals.json");

            if (!TryWrite(target, text, out jsonPath))
            {
                // 协议表所在目录不可写时退到程序目录
                TryWrite(Path.Combine(AppContext.BaseDirectory, baseName + ".signals.json"), text, out jsonPath);
            }

            return jsonPath != null;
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

        // ---------------- xlsx 读取 ----------------

        private static List<string> ReadSharedStrings(ZipArchive archive)
        {
            var result = new List<string>();

            var entry = archive.GetEntry("xl/sharedStrings.xml");
            if (entry == null) return result;

            var doc = LoadXml(entry);
            var nodes = doc.SelectNodes("/*[local-name()='sst']/*[local-name()='si']");
            if (nodes == null) return result;

            foreach (XmlNode node in nodes) result.Add(CollectText(node));

            return result;
        }

        private static List<SheetRef> ReadSheets(ZipArchive archive)
        {
            var sheets = new List<SheetRef>();

            var workbook = archive.GetEntry("xl/workbook.xml");
            var rels = archive.GetEntry("xl/_rels/workbook.xml.rels");
            if (workbook == null || rels == null) return sheets;

            var targets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var relDoc = LoadXml(rels);
            var relNodes = relDoc.SelectNodes("/*[local-name()='Relationships']/*[local-name()='Relationship']");
            if (relNodes != null)
            {
                foreach (XmlNode node in relNodes)
                {
                    var element = node as XmlElement;
                    if (element == null) continue;

                    string id = element.GetAttribute("Id");
                    string target = element.GetAttribute("Target");
                    if (id.Length == 0 || target.Length == 0) continue;

                    if (target.StartsWith("/", StringComparison.Ordinal)) target = target.TrimStart('/');
                    else if (!target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)) target = "xl/" + target;

                    targets[id] = target.Replace('\\', '/');
                }
            }

            var doc = LoadXml(workbook);
            var nodes = doc.SelectNodes("/*[local-name()='workbook']/*[local-name()='sheets']/*[local-name()='sheet']");
            if (nodes == null) return sheets;

            foreach (XmlNode node in nodes)
            {
                var element = node as XmlElement;
                if (element == null) continue;

                string name = element.GetAttribute("name");
                string rid = element.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
                if (rid.Length == 0) rid = element.GetAttribute("r:id");

                string target;
                if (rid.Length == 0 || !targets.TryGetValue(rid, out target)) continue;

                sheets.Add(new SheetRef { Name = name, Path = target });
            }

            return sheets;
        }

        private static List<Dictionary<int, string>> ReadRows(ZipArchive archive, string entryPath, List<string> shared)
        {
            var rows = new List<Dictionary<int, string>>();

            var entry = archive.GetEntry(entryPath);
            if (entry == null) return rows;

            var doc = LoadXml(entry);
            var rowNodes = doc.SelectNodes("/*[local-name()='worksheet']/*[local-name()='sheetData']/*[local-name()='row']");
            if (rowNodes == null) return rows;

            foreach (XmlNode rowNode in rowNodes)
            {
                var row = new Dictionary<int, string>();
                int fallback = 0;

                foreach (XmlNode cellNode in rowNode.ChildNodes)
                {
                    var cell = cellNode as XmlElement;
                    if (cell == null || cell.LocalName != "c") continue;

                    string reference = cell.GetAttribute("r");
                    int column = reference.Length > 0 ? ColumnIndex(reference) : fallback;
                    if (column < 0) continue;

                    fallback = column + 1;
                    row[column] = CellText(cell, shared);
                }

                rows.Add(row);
            }

            return rows;
        }

        private static XmlDocument LoadXml(ZipArchiveEntry entry)
        {
            var doc = new XmlDocument { XmlResolver = null };
            using (var stream = entry.Open())
            {
                doc.Load(stream);
            }
            return doc;
        }

        private static string CellText(XmlElement cell, List<string> shared)
        {
            string type = cell.GetAttribute("t");

            if (string.Equals(type, "inlineStr", StringComparison.OrdinalIgnoreCase))
            {
                var inline = cell.SelectSingleNode("*[local-name()='is']");
                return inline == null ? string.Empty : CollectText(inline);
            }

            var value = cell.SelectSingleNode("*[local-name()='v']");
            string raw = value == null ? string.Empty : value.InnerText;

            if (string.Equals(type, "s", StringComparison.OrdinalIgnoreCase))
            {
                int index;
                if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out index) &&
                    index >= 0 && index < shared.Count)
                {
                    return shared[index];
                }
                return string.Empty;
            }

            return raw ?? string.Empty;
        }

        /// <summary>共享字符串用富文本（多个 r/t）存时要把每段拼起来。</summary>
        private static string CollectText(XmlNode node)
        {
            var builder = new StringBuilder();
            var texts = node.SelectNodes(".//*[local-name()='t']");
            if (texts == null) return string.Empty;

            foreach (XmlNode text in texts) builder.Append(text.InnerText);

            return builder.ToString();
        }

        private static int ColumnIndex(string reference)
        {
            int index = 0;
            bool found = false;

            foreach (char ch in reference)
            {
                if (ch >= 'A' && ch <= 'Z') index = index * 26 + (ch - 'A' + 1);
                else if (ch >= 'a' && ch <= 'z') index = index * 26 + (ch - 'a' + 1);
                else break;
                found = true;
            }

            return found ? index - 1 : -1;
        }

        // ---------------- 单元格内容解析 ----------------

        private static int FindHeaderRow(List<Dictionary<int, string>> rows)
        {
            int limit = Math.Min(rows.Count, 8);

            for (int i = 0; i < limit; i++)
            {
                if (CellContains(rows[i], ColMessageName, "msg name")) return i;
            }

            return -1;
        }

        private static string Cell(Dictionary<int, string> row, int column)
        {
            string text;
            return row.TryGetValue(column, out text) ? (text ?? string.Empty) : string.Empty;
        }

        private static bool CellContains(Dictionary<int, string> row, int column, string keyword)
        {
            return Cell(row, column).Replace("\n", " ").Replace("\r", " ")
                .IndexOf(keyword, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>报文标识符：0x 前缀、末尾偶尔带一个 x（如 0x19FF8828x）。</summary>
        private static bool TryParseId(string text, out uint id)
        {
            id = 0;
            var clean = (text ?? string.Empty).Trim();
            if (clean.Length == 0) return false;

            if (clean.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) clean = clean.Substring(2);
            clean = clean.TrimEnd('x', 'X');

            return clean.Length > 0 && uint.TryParse(clean, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out id);
        }

        private static double? NumOrNull(string text)
        {
            var clean = (text ?? string.Empty).Trim();
            if (clean.Length == 0) return null;

            double value;
            return double.TryParse(clean, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value : (double?)null;
        }

        /// <summary>“0x0:xxx\n0x1:yyy” 解析成 原始值 → 文本。</summary>
        private static Dictionary<string, string> ParseValues(string text)
        {
            var result = new Dictionary<string, string>();
            if (string.IsNullOrWhiteSpace(text)) return result;

            var lines = text.Replace("\r", string.Empty).Split('\n');

            foreach (var line in lines)
            {
                var content = line.Trim();
                if (content.Length == 0) continue;

                int colon = content.IndexOfAny(new[] { ':', '：' });
                if (colon <= 0) continue;

                var key = content.Substring(0, colon).Trim();
                var label = content.Substring(colon + 1).Trim();
                if (label.Length == 0) continue;

                if (key.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) key = key.Substring(2);

                long raw;
                if (!long.TryParse(key, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out raw)) continue;

                result[raw.ToString(CultureInfo.InvariantCulture)] = label;
            }

            return result;
        }
    }
}
