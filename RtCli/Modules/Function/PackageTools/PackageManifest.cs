using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RtCli.Modules.Function.PackageTools
{
    /// <summary>包类型</summary>
    public static class PackageTypes
    {
        /// <summary>实例包: 可被 RtCli(ct import) 与面板导入为单个实例</summary>
        public const string Instance = "instance";
        /// <summary>全项目包: 含配置文件、实例与设置, 可整体还原到另一套 RtCli</summary>
        public const string Project = "project";
    }

    /// <summary>包的通用约定(清单文件名 / 内部目录名)</summary>
    public static class PackageSpec
    {
        public const string ManifestFileName = "rutcitrus-package.json";
        public const string InstanceDir = "instance";
        public const string ProjectDir = "project";
        public const string FormatName = "rutcitrus-package";
        public const int FormatVersion = 1;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static string WriteManifest(PackageManifest manifest, string targetDir)
        {
            var path = Path.Combine(targetDir, ManifestFileName);
            File.WriteAllText(path, JsonSerializer.Serialize(manifest, JsonOptions));
            return path;
        }

        public static PackageManifest ReadManifest(string dirOrZip)
        {
            var dir = dirOrZip;
            string? temp = null;
            try
            {
                if (File.Exists(dirOrZip))
                {
                    temp = PackageArchive.ExtractToTemp(dirOrZip);
                    dir = temp;
                }
                return ReadManifestFromDir(dir);
            }
            finally
            {
                if (temp != null)
                    PackageArchive.TryDeleteDir(temp);
            }
        }

        /// <summary>从已解压的包目录读取清单</summary>
        public static PackageManifest ReadManifestFromDir(string dir)
        {
            var path = Path.Combine(dir, ManifestFileName);
            if (!File.Exists(path))
                throw new InvalidDataException($"不是有效的 RutCitrus 包: 缺少 {ManifestFileName}");

            var manifest = JsonSerializer.Deserialize<PackageManifest>(File.ReadAllText(path), JsonOptions);
            if (manifest == null)
                throw new InvalidDataException("包清单解析失败");

            manifest.Normalize();
            return manifest;
        }
    }

    /// <summary>包清单(写入包根部 rutcitrus-package.json)</summary>
    public class PackageManifest
    {
        public string Format { get; set; } = PackageSpec.FormatName;
        public int FormatVersion { get; set; } = PackageSpec.FormatVersion;
        /// <summary>instance | project</summary>
        public string Type { get; set; } = PackageTypes.Instance;
        public string Name { get; set; } = "";
        public string Description { get; set; } = "";
        public string Version { get; set; } = "1.0.0";
        public string Author { get; set; } = "";
        public string CreatedAt { get; set; } = "";
        public string Tool { get; set; } = "RtCli";

        public InstancePackageInfo? Instance { get; set; }
        public ProjectPackageInfo? Project { get; set; }

        public void Normalize()
        {
            Type = string.Equals(Type, PackageTypes.Project, StringComparison.OrdinalIgnoreCase)
                ? PackageTypes.Project
                : PackageTypes.Instance;
            if (string.IsNullOrWhiteSpace(Name))
                Name = Type == PackageTypes.Project ? "RtCli 全项目包" : (Instance?.Id ?? "实例包");
            Instance ??= Type == PackageTypes.Instance ? new InstancePackageInfo() : null;
            Project ??= Type == PackageTypes.Project ? new ProjectPackageInfo() : null;
        }
    }

    /// <summary>实例包信息: 对应 config.yml 的 server_list 条目 + 工作目录文件</summary>
    public class InstancePackageInfo
    {
        public string Id { get; set; } = "";
        public string ServerName { get; set; } = "";
        public string AnalyzerMode { get; set; } = "RM";
        /// <summary>工作目录(相对 RtCli 根目录; 为空则由导入方决定)</summary>
        public string WorkPath { get; set; } = "";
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

        /// <summary>是否包含工作目录文件(instance/ 目录)</summary>
        public bool IncludeFiles { get; set; } = true;
        public int FileCount { get; set; }
        public long SizeBytes { get; set; }
    }

    /// <summary>全项目包信息: 配置文件 + 实例 + 设置 (+ 可选项目本体)</summary>
    public class ProjectPackageInfo
    {
        /// <summary>是否包含 Content/Data 下的配置文件(含面板数据/设置)</summary>
        public bool IncludeConfig { get; set; } = true;
        /// <summary>包含的实例 ID 列表</summary>
        public System.Collections.Generic.List<string> Instances { get; set; } = new();
        /// <summary>是否包含实例工作目录文件</summary>
        public bool IncludeInstanceFiles { get; set; } = true;
        /// <summary>是否包含项目本体文件(RtCli 程序与扩展等, 排除配置/日志/备份)</summary>
        public bool IncludeProjectFiles { get; set; }
        public int FileCount { get; set; }
        public long SizeBytes { get; set; }
    }
}
