using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RtCli.Modules.Function.PackageTools
{
    /// <summary>包内 config.yml 的常用配置项读写(逐行处理, 保留原有注释与顺序)</summary>
    public static class ConfigAssistant
    {
        /// <summary>在包内定位 RtCli 的 config.yml</summary>
        public static string? Locate(string packageRoot)
        {
            var candidates = new[]
            {
                Path.Combine(packageRoot, PackageSpec.ProjectDir, "Content", "Data", "config.yml"),
                Path.Combine(packageRoot, "Content", "Data", "config.yml")
            };
            return candidates.FirstOrDefault(File.Exists);
        }

        /// <summary>读取顶层标量项; 不存在返回 null</summary>
        public static string? GetScalar(string ymlPath, string key)
        {
            foreach (var line in File.ReadAllLines(ymlPath))
            {
                if (line.Length == 0 || char.IsWhiteSpace(line[0])) continue;
                var idx = line.IndexOf(':');
                if (idx <= 0) continue;
                if (!string.Equals(line[..idx].Trim(), key, StringComparison.Ordinal)) continue;
                return line[(idx + 1)..].Trim().Trim('"', '\'');
            }
            return null;
        }

        public static bool GetBool(string ymlPath, string key, bool fallback = false)
        {
            var value = GetScalar(ymlPath, key);
            return bool.TryParse(value, out var parsed) ? parsed : fallback;
        }

        public static int GetInt(string ymlPath, string key, int fallback)
            => int.TryParse(GetScalar(ymlPath, key), out var parsed) ? parsed : fallback;

        /// <summary>写入顶层标量项: 存在则替换该行, 不存在则追加到末尾</summary>
        public static void SetScalar(string ymlPath, string key, string value)
        {
            var lines = File.ReadAllLines(ymlPath).ToList();
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Length == 0 || char.IsWhiteSpace(line[0])) continue;
                var idx = line.IndexOf(':');
                if (idx <= 0) continue;
                if (!string.Equals(line[..idx].Trim(), key, StringComparison.Ordinal)) continue;
                lines[i] = $"{key}: {value}";
                File.WriteAllLines(ymlPath, lines);
                return;
            }
            lines.Add($"{key}: {value}");
            File.WriteAllLines(ymlPath, lines);
        }
    }
}
