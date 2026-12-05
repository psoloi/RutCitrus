using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace RtCli.Modules.Unit
{
    /// <summary>
    /// 配置文件敏感值掩码。
    /// 下发给面板/外部的 YAML 文本中, 密钥类字段只回显掩码(首尾各 4 位 + ****);
    /// 保存时若值仍是掩码(含 ****), 则用磁盘上的现值回填, 避免掩码覆盖真实密钥。
    /// 按"缩进层级路径"匹配, 因此 server_list 下不同服务端的 rcon_password 不会互相串值。
    /// </summary>
    internal static class ConfigSecretMask
    {
        /// <summary>敏感键名(大小写不敏感)</summary>
        private static readonly HashSet<string> SensitiveKeys = new(StringComparer.OrdinalIgnoreCase)
        {
            "grpc_auth_key", "rcon_password", "management_secret", "api_key",
            "password", "secret", "token"
        };

        /// <summary>YAML 键值行: 捕获缩进/键/值/行尾注释</summary>
        private static readonly Regex KeyLineRegex = new(
            @"^(?<indent>[ \t]*)(?<key>[A-Za-z0-9_\-\.]+)[ \t]*:[ \t]*(?<value>.*?)(?<comment>[ \t]+#.*)?$",
            RegexOptions.Compiled);

        /// <summary>不应掩码的值(YAML 空值/块标量/流式结构/锚点)</summary>
        private static bool IsMaskableValue(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            char first = value[0];
            if (first == '|' || first == '>' || first == '[' || first == '{' || first == '&' || first == '*')
                return false;
            return !value.Equals("~", StringComparison.Ordinal)
                && !value.Equals("null", StringComparison.OrdinalIgnoreCase);
        }

        private sealed class SensitiveEntry
        {
            public int LineIndex;
            public string Path = "";
            public string Value = "";
            public string Comment = "";
            public string Prefix = "";
        }

        /// <summary>把文本中的敏感值替换为掩码(用于下发)</summary>
        public static string Mask(string content)
        {
            if (string.IsNullOrEmpty(content)) return content ?? "";

            var entries = Collect(content);
            if (entries.Count == 0) return content;

            var lines = SplitLines(content, out string newline);
            foreach (var e in entries)
            {
                string masked = MaskValue(e.Value);
                if (string.Equals(masked, e.Value, StringComparison.Ordinal)) continue;
                lines[e.LineIndex] = e.Prefix + masked + e.Comment;
            }
            return string.Join(newline, lines);
        }

        /// <summary>保存前把仍是掩码的敏感值回填为磁盘上的现值(避免掩码覆盖真实密钥)</summary>
        public static string Restore(string newContent, string currentContent)
        {
            if (string.IsNullOrEmpty(newContent)) return newContent ?? "";
            if (string.IsNullOrEmpty(currentContent)) return newContent;

            var currentByPath = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var e in Collect(currentContent))
            {
                if (e.Value.Contains("****", StringComparison.Ordinal)) continue;
                if (!currentByPath.ContainsKey(e.Path)) currentByPath[e.Path] = e.Value;
            }
            if (currentByPath.Count == 0) return newContent;

            var entries = Collect(newContent);
            if (entries.Count == 0) return newContent;

            var lines = SplitLines(newContent, out string newline);
            foreach (var e in entries)
            {
                if (!e.Value.Contains("****", StringComparison.Ordinal)) continue;
                if (!currentByPath.TryGetValue(e.Path, out string original)) continue;
                lines[e.LineIndex] = e.Prefix + original + e.Comment;
            }
            return string.Join(newline, lines);
        }

        /// <summary>扫描文本中的敏感键值行(带缩进层级路径, 便于区分同名键)</summary>
        private static List<SensitiveEntry> Collect(string content)
        {
            var result = new List<SensitiveEntry>();
            if (string.IsNullOrEmpty(content)) return result;

            var stack = new List<(int Indent, string Key)>();
            string[] lines = SplitLines(content, out _);

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                if (line.Length == 0) continue;

                // 序列项("- key: value")把前导的 '-' 视为缩进, 保证层级路径仍可构建
                int lead = 0;
                while (lead < line.Length && (line[lead] == ' ' || line[lead] == '\t' || line[lead] == '-')) lead++;
                string parseLine = new string(' ', lead) + line[lead..];

                string trimmed = parseLine.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] == '#') continue;

                var m = KeyLineRegex.Match(parseLine);
                if (!m.Success) continue;

                int indent = m.Groups["indent"].Value.Length;
                string key = m.Groups["key"].Value;
                string value = m.Groups["value"].Value;
                string comment = m.Groups["comment"].Success ? m.Groups["comment"].Value : "";

                while (stack.Count > 0 && stack[^1].Indent >= indent) stack.RemoveAt(stack.Count - 1);

                if (value.Length == 0)
                {
                    // 父节点(映射/序列), 参与路径构建
                    stack.Add((indent, key));
                    continue;
                }

                if (!SensitiveKeys.Contains(key)) continue;
                if (!IsMaskableValue(value)) continue;

                string path = string.Join(".", stack.Select(s => s.Key).Append(key));
                result.Add(new SensitiveEntry
                {
                    LineIndex = i,
                    Path = path,
                    Value = value,
                    Comment = comment,
                    Prefix = parseLine.Substring(0, m.Groups["value"].Index)
                });
            }

            return result;
        }

        private static string MaskValue(string value)
        {
            string quote = "";
            string inner = value;
            if (value.Length >= 2 && (value[0] == '"' || value[0] == '\'') && value[^1] == value[0])
            {
                quote = value[0].ToString();
                inner = value[1..^1];
            }
            if (inner.Length == 0) return value;

            string masked = inner.Length <= 8 ? "****" : inner[..4] + "****" + inner[^4..];
            return quote + masked + quote;
        }

        private static string[] SplitLines(string content, out string newline)
        {
            newline = content.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
            return content.Replace("\r\n", "\n").Split('\n');
        }
    }
}
