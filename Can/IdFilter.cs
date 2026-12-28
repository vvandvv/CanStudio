using System;
using System.Collections.Generic;

namespace CanStudio.Can
{
    /// <summary>
    /// 接收区的 ID 过滤规则。逗号分隔表示“或”；X / * / ? 表示一位任意十六进制；
    /// a~b 表示闭区间（十六进制数值）。标准帧按 3 位、扩展帧按 8 位文本比对。
    /// </summary>
    public sealed class IdFilter
    {
        private readonly List<Rule> _rules = new List<Rule>();

        public int RuleCount
        {
            get { return _rules.Count; }
        }

        public static bool TryParse(string text, out IdFilter filter, out string error)
        {
            filter = null;
            error = null;

            var content = (text ?? string.Empty)
                .Replace('，', ',')
                .Replace('；', ',')
                .Replace(';', ',');

            var tokens = content.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries);

            var result = new IdFilter();
            foreach (var raw in tokens)
            {
                var token = raw.Trim();
                if (token.Length == 0) continue;

                int tilde = token.IndexOf('~');
                if (tilde >= 0)
                {
                    uint from;
                    uint to;
                    if (!TryParseHex(token.Substring(0, tilde), out from) ||
                        !TryParseHex(token.Substring(tilde + 1), out to))
                    {
                        error = "范围“" + token + "”必须是十六进制，例如 05111111~05333333";
                        return false;
                    }
                    if (from > to)
                    {
                        var swap = from;
                        from = to;
                        to = swap;
                    }
                    result._rules.Add(Rule.Range(from, to));
                    continue;
                }

                var pattern = token.ToUpperInvariant();
                foreach (var ch in pattern)
                {
                    if (!IsHexDigit(ch) && ch != 'X' && ch != '*' && ch != '?')
                    {
                        error = "“" + token + "”含有非法字符：" + ch;
                        return false;
                    }
                }

                result._rules.Add(Rule.ForPattern(pattern));
            }

            filter = result;
            return true;
        }

        public bool IsMatch(CanFrame frame)
        {
            if (_rules.Count == 0) return true;
            if (frame == null) return false;

            var text = frame.Extended ? frame.Id.ToString("X8") : frame.Id.ToString("X3");

            foreach (var rule in _rules)
            {
                if (rule.IsRange)
                {
                    if (frame.Id >= rule.From && frame.Id <= rule.To) return true;
                    continue;
                }

                if (rule.Pattern.Length != text.Length) continue;
                if (MatchPattern(rule.Pattern, text)) return true;
            }

            return false;
        }

        private static bool MatchPattern(string pattern, string text)
        {
            for (int i = 0; i < pattern.Length; i++)
            {
                var ch = pattern[i];
                if (ch == 'X' || ch == '*' || ch == '?') continue;
                if (ch != text[i]) return false;
            }
            return true;
        }

        private static bool IsHexDigit(char ch)
        {
            return (ch >= '0' && ch <= '9') ||
                   (ch >= 'A' && ch <= 'F') ||
                   (ch >= 'a' && ch <= 'f');
        }

        private static bool TryParseHex(string text, out uint value)
        {
            value = 0;
            var content = (text ?? string.Empty).Trim();
            if (content.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) content = content.Substring(2);
            if (content.Length == 0 || content.Length > 8) return false;
            foreach (var ch in content)
            {
                if (!IsHexDigit(ch)) return false;
            }
            return uint.TryParse(content, System.Globalization.NumberStyles.HexNumber,
                System.Globalization.CultureInfo.InvariantCulture, out value);
        }

        private sealed class Rule
        {
            public bool IsRange;
            public string Pattern;
            public uint From;
            public uint To;

            public static Rule Range(uint from, uint to)
            {
                var rule = new Rule();
                rule.IsRange = true;
                rule.From = from;
                rule.To = to;
                return rule;
            }

            public static Rule ForPattern(string pattern)
            {
                var rule = new Rule();
                rule.IsRange = false;
                rule.Pattern = pattern;
                return rule;
            }
        }
    }
}
