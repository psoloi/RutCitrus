using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace RtCli.Modules.Function.PackageTools
{
    /// <summary>从 RtCli 安装目录读取出的实例信息</summary>
    public class RtCliInstanceInfo
    {
        public string Id { get; set; } = "";
        public string ServerName { get; set; } = "";
        /// <summary>实例备注(来自 server_data.json)</summary>
        public string Description { get; set; } = "";
        public string AnalyzerMode { get; set; } = "RM";
        /// <summary>config.yml 中记录的工作目录(可能是相对路径)</summary>
        public string WorkPath { get; set; } = "";
        /// <summary>解析后的绝对工作目录</summary>
        public string FullWorkPath { get; set; } = "";
        public string RunServerFlags { get; set; } = "";
        public string JavaPath { get; set; } = "";
        public string RconHost { get; set; } = "127.0.0.1";
        public int RconPort { get; set; } = 25575;
        public string RconPassword { get; set; } = "";
        public string ManagementHost { get; set; } = "localhost";
        public int ManagementPort { get; set; }
        public string ManagementSecret { get; set; } = "";
        public bool ManagementTlsEnabled { get; set; }
        public bool AutoRestart { get; set; }
        public int AutoRestartMaxRetries { get; set; } = 3;

        public bool WorkPathExists => !string.IsNullOrEmpty(FullWorkPath) && Directory.Exists(FullWorkPath);
        public int FileCount => WorkPathExists ? PackageArchive.CountFiles(FullWorkPath) : 0;
        public long SizeBytes => WorkPathExists ? PackageArchive.SizeOf(FullWorkPath) : 0;

        public override string ToString()
        {
            var files = WorkPathExists ? $"{FileCount} 个文件" : "工作目录缺失";
            return $"{Id}  ·  {ServerName}  ({AnalyzerMode}, {files})";
        }
    }

    /// <summary>RtCli 安装目录快照: 配置路径 + 实例列表</summary>
    public class RtCliProject
    {
        public string Root { get; private set; } = "";
        public string DataPath { get; private set; } = "";
        public List<RtCliInstanceInfo> Instances { get; } = new();

        public static RtCliProject Load(string root)
        {
            root = Path.GetFullPath(root);
            var project = new RtCliProject
            {
                Root = root,
                DataPath = Path.Combine(root, "Content", "Data")
            };

            var configPath = Path.Combine(project.DataPath, "config.yml");
            if (!File.Exists(configPath))
                throw new FileNotFoundException($"未找到 config.yml, 请确认所选目录是 RtCli 安装目录: {configPath}");

            var yaml = new DeserializerBuilder()
                .WithNamingConvention(UnderscoredNamingConvention.Instance)
                .IgnoreUnmatchedProperties()
                .Build()
                .Deserialize<YamlConfig>(File.ReadAllText(configPath)) ?? new YamlConfig();

            var descriptions = ReadInstanceDescriptions(Path.Combine(project.DataPath, "server_data.json"));

            foreach (var (id, entry) in (yaml.ServerList ?? new Dictionary<string, YamlServerEntry>()))
            {
                var info = new RtCliInstanceInfo
                {
                    Id = id,
                    ServerName = string.IsNullOrWhiteSpace(entry.ServerName) ? id : entry.ServerName,
                    AnalyzerMode = string.IsNullOrWhiteSpace(entry.AnalyzerMode) ? "RM" : entry.AnalyzerMode,
                    WorkPath = entry.WorkPath ?? "",
                    RunServerFlags = entry.RunServerFlags ?? "",
                    JavaPath = entry.JavaPath ?? "",
                    RconHost = string.IsNullOrWhiteSpace(entry.RconHost) ? "127.0.0.1" : entry.RconHost,
                    RconPort = entry.RconPort,
                    RconPassword = entry.RconPassword ?? "",
                    ManagementHost = string.IsNullOrWhiteSpace(entry.ManagementHost) ? "localhost" : entry.ManagementHost,
                    ManagementPort = entry.ManagementPort,
                    ManagementSecret = entry.ManagementSecret ?? "",
                    ManagementTlsEnabled = entry.ManagementTlsEnabled,
                    AutoRestart = entry.AutoRestart,
                    AutoRestartMaxRetries = entry.AutoRestartMaxRetries
                };
                info.FullWorkPath = string.IsNullOrWhiteSpace(info.WorkPath)
                    ? ""
                    : (Path.IsPathRooted(info.WorkPath) ? info.WorkPath : Path.Combine(root, info.WorkPath));
                if (descriptions.TryGetValue(id, out var desc))
                    info.Description = desc;
                project.Instances.Add(info);
            }

            return project;
        }

        /// <summary>读取 server_data.json 中的实例备注(仅用于展示, 读不到不影响)</summary>
        private static Dictionary<string, string> ReadInstanceDescriptions(string path)
        {
            var map = new Dictionary<string, string>();
            try
            {
                if (!File.Exists(path)) return map;
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("Instances", out var arr))
                {
                    foreach (var item in arr.EnumerateArray())
                    {
                        var id = item.TryGetProperty("Id", out var idEl) ? idEl.GetString() : null;
                        var desc = item.TryGetProperty("Description", out var dEl) ? dEl.GetString() : null;
                        if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(desc))
                            map[id] = desc!;
                    }
                }
            }
            catch { /* 元数据损坏不影响打包 */ }
            return map;
        }

        /// <summary>把绝对路径转换为相对 RtCli 根目录的路径(不在根目录内则返回原值)</summary>
        public string ToRelative(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return "";
            try
            {
                return PackageArchive.IsUnder(fullPath, Root)
                    ? Path.GetRelativePath(Root, fullPath).Replace('\\', '/')
                    : fullPath;
            }
            catch
            {
                return fullPath;
            }
        }

        // ==== config.yml 反序列化模型(仅取需要的字段) ====
        private class YamlConfig
        {
            public Dictionary<string, YamlServerEntry>? ServerList { get; set; }
        }

        private class YamlServerEntry
        {
            public string ServerName { get; set; } = "";
            public string AnalyzerMode { get; set; } = "";
            public string WorkPath { get; set; } = "";
            public string RunServerFlags { get; set; } = "";
            public string JavaPath { get; set; } = "";
            public string RconHost { get; set; } = "";
            public int RconPort { get; set; }
            public string RconPassword { get; set; } = "";
            public string ManagementHost { get; set; } = "";
            public int ManagementPort { get; set; }
            public string ManagementSecret { get; set; } = "";
            public bool ManagementTlsEnabled { get; set; }
            public bool AutoRestart { get; set; }
            public int AutoRestartMaxRetries { get; set; }
        }
    }
}
