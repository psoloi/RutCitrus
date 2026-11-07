using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using RtCli.Modules.Unit;
using Spectre.Console;

namespace RtCli.Modules.Function
{
    /// <summary>
    /// RutCitrus 包导入: 支持包管理器生成的实例包与全项目包。
    /// 包结构:
    ///   rutcitrus-package.json   清单(类型/元数据)
    ///   instance/                实例包工作目录内容
    ///   project/                 全项目包(镜像 RtCli 安装目录)
    /// </summary>
    public static class PackageImporter
    {
        public const string ManifestFileName = "rutcitrus-package.json";
        private const string InstanceDir = "instance";
        private const string ProjectDir = "project";

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        /// <summary>导入包(根据清单类型自动分派)</summary>
        public static (bool Success, string Message) Import(string path, string? instanceIdOverride = null)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path))
                    return (false, "请指定包路径");

                path = path.Trim().Trim('"');
                string? temp = null;
                try
                {
                    var dir = path;
                    if (File.Exists(path))
                    {
                        temp = ExtractToTemp(path);
                        dir = temp;
                    }
                    else if (!Directory.Exists(path))
                    {
                        return (false, $"包不存在: {path}");
                    }

                    var manifestPath = Path.Combine(dir, ManifestFileName);
                    if (!File.Exists(manifestPath))
                        return (false, $"不是有效的 RutCitrus 包: 缺少 {ManifestFileName}");

                    var manifest = JsonSerializer.Deserialize<PackageManifestDto>(File.ReadAllText(manifestPath), JsonOptions);
                    if (manifest == null)
                        return (false, "包清单解析失败");

                    return string.Equals(manifest.Type, "project", StringComparison.OrdinalIgnoreCase)
                        ? ImportProject(dir, manifest)
                        : ImportInstance(dir, manifest, instanceIdOverride);
                }
                finally
                {
                    if (temp != null) TryDeleteDir(temp);
                }
            }
            catch (Exception ex)
            {
                return (false, "导入失败: " + ex.Message);
            }
        }

        // ================= 实例包 =================
        private static (bool Success, string Message) ImportInstance(string dir, PackageManifestDto manifest, string? idOverride)
        {
            var info = manifest.Instance;
            if (info == null)
                return (false, "包内缺少实例信息(instance)");

            ServerDataManager.Load();

            var baseId = string.IsNullOrWhiteSpace(idOverride) ? info.Id : idOverride!;
            baseId = SanitizeId(baseId);
            var id = MakeUniqueId(baseId);

            // 工作目录: 优先沿用包内相对路径, 冲突或绝对路径则回收到 Content/Servers/<id>
            var workPath = (info.WorkPath ?? "").Replace('\\', '/').Trim('/');
            if (string.IsNullOrWhiteSpace(workPath) || Path.IsPathRooted(workPath)
                || Config.App.ServerList.Values.Any(s => PathsEqual(s.WorkPath, workPath)))
            {
                workPath = "Content/Servers/" + id;
            }

            var (ok, msg) = ServerDataManager.CreateInstance(
                id,
                string.IsNullOrWhiteSpace(info.ServerName) ? id : info.ServerName,
                workPath,
                info.JavaPath ?? "",
                info.RunServerFlags ?? "",
                string.IsNullOrWhiteSpace(info.AnalyzerMode) ? "RM" : info.AnalyzerMode,
                "");

            if (!ok)
                return (false, msg);

            // CreateInstance 只写入基础字段, 这里补齐 RCON / 管理协议 / 自动重启
            if (Config.App.ServerList.TryGetValue(id, out var entry))
            {
                entry.RconHost = info.RconHost ?? entry.RconHost;
                entry.RconPort = info.RconPort > 0 ? info.RconPort : entry.RconPort;
                entry.RconPassword = info.RconPassword ?? "";
                entry.ManagementHost = info.ManagementHost ?? entry.ManagementHost;
                entry.ManagementPort = info.ManagementPort;
                entry.ManagementSecret = info.ManagementSecret ?? "";
                entry.ManagementTlsEnabled = info.ManagementTlsEnabled;
                entry.AutoRestart = info.AutoRestart;
                entry.AutoRestartMaxRetries = info.AutoRestartMaxRetries;
                Config.SaveCurrentConfig();
            }

            int files = 0;
            var fullWork = Path.GetFullPath(workPath);
            var instanceSrc = Path.Combine(dir, InstanceDir);
            if (Directory.Exists(instanceSrc))
            {
                Directory.CreateDirectory(fullWork);
                files = ExtractDirectory(instanceSrc, fullWork);
            }
            if (files == 0)
            {
                // 兼容把服务端文件直接放在包根的包(instance/ 为空时)
                files = ExtractRootPayload(dir, fullWork);
            }

            Output.Log($"实例包已导入: [green]{id}[/] (文件 {files} 个)", 1, "Package");
            Output.Log($"工作目录: {Path.GetFullPath(workPath)}", 1, "Package");
            return (true, $"实例 '{id}' 导入成功");
        }

        // ================= 全项目包 =================
        private static (bool Success, string Message) ImportProject(string dir, PackageManifestDto manifest)
        {
            var projectSrc = Path.Combine(dir, ProjectDir);
            if (!Directory.Exists(projectSrc))
                return (false, $"包内缺少 {ProjectDir}/ 目录");

            var root = Path.GetFullPath(".");
            // 覆盖前备份目标配置
            var dataSrc = Path.Combine(projectSrc, "Content", "Data");
            if (Directory.Exists(dataSrc))
            {
                var backup = Path.Combine(Config.DataPath, ".import_backup_" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                foreach (var file in Directory.EnumerateFiles(dataSrc))
                {
                    var existing = Path.Combine(Config.DataPath, Path.GetFileName(file));
                    if (!File.Exists(existing)) continue;
                    Directory.CreateDirectory(backup);
                    File.Copy(existing, Path.Combine(backup, Path.GetFileName(existing)), overwrite: true);
                }
                if (Directory.Exists(backup))
                    Output.Log($"已备份原配置: {backup}", 1, "Package");
            }

            var files = ExtractDirectory(projectSrc, root, skipIfExists: false);
            Config.ReloadAll();
            ServerDataManager.Load();

            Output.Log($"全项目包已导入: [green]{manifest.Name}[/] (文件 {files} 个)", 1, "Package");
            Output.Log("配置已热重载; 若某个实例正在运行, 建议重启该实例使新文件生效。", 1, "Package");
            return (true, "全项目包导入成功");
        }

        // ================= 工具 =================
        private static bool PathsEqual(string? a, string? b)
        {
            if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
            try
            {
                return Path.GetFullPath(a).TrimEnd(Path.DirectorySeparatorChar, '/')
                    .Equals(Path.GetFullPath(b).TrimEnd(Path.DirectorySeparatorChar, '/'), StringComparison.OrdinalIgnoreCase);
            }
            catch { return false; }
        }

        private static string SanitizeId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return "imported";
            var chars = id.Trim().Where(c => !Path.GetInvalidFileNameChars().Contains(c) && c != '/').ToArray();
            var clean = new string(chars);
            return string.IsNullOrEmpty(clean) ? "imported" : clean;
        }

        private static string MakeUniqueId(string baseId)
        {
            var id = baseId;
            int n = 2;
            while (Config.App.ServerList.ContainsKey(id) || ServerDataManager.Data.Instances.Any(i => i.Id == id))
            {
                id = $"{baseId}-{n}";
                n++;
            }
            return id;
        }

        /// <summary>兼容旧包: 把包根(排除清单与 instance/project 目录)的文件写入目标目录</summary>
        private static int ExtractRootPayload(string dir, string targetDir)
        {
            int count = 0;
            foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(dir, file);
                var top = rel.Split(Path.DirectorySeparatorChar, '/')[0];
                if (top.Equals(ManifestFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (top.Equals(InstanceDir, StringComparison.OrdinalIgnoreCase)) continue;
                if (top.Equals(ProjectDir, StringComparison.OrdinalIgnoreCase)) continue;

                var dst = Path.Combine(targetDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, overwrite: true);
                count++;
            }
            return count;
        }

        /// <summary>解压目录内容到目标; 返回写入文件数</summary>
        private static int ExtractDirectory(string sourceDir, string targetDir, bool skipIfExists = false)
        {
            int count = 0;
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file);
                var dst = Path.Combine(targetDir, rel);
                if (skipIfExists && File.Exists(dst)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, overwrite: true);
                count++;
            }
            return count;
        }

        private static string ExtractToTemp(string zipPath)
        {
            var dir = Path.Combine(Path.GetTempPath(), "rtci_import_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var fullTarget = Path.GetFullPath(dir);

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var dest = Path.GetFullPath(Path.Combine(fullTarget, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("包内条目路径非法: " + entry.FullName);
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
            return dir;
        }

        private static void TryDeleteDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { /* 临时目录清理失败忽略 */ }
        }

        // ================= 清单模型(只读取需要的字段) =================
        private class PackageManifestDto
        {
            public string Format { get; set; } = "";
            public int FormatVersion { get; set; }
            public string Type { get; set; } = "instance";
            public string Name { get; set; } = "";
            public string Description { get; set; } = "";
            public string Version { get; set; } = "";
            public string Author { get; set; } = "";
            public string CreatedAt { get; set; } = "";
            public InstanceInfoDto? Instance { get; set; }
            public ProjectInfoDto? Project { get; set; }
        }

        private class InstanceInfoDto
        {
            public string Id { get; set; } = "";
            public string ServerName { get; set; } = "";
            public string AnalyzerMode { get; set; } = "RM";
            public string WorkPath { get; set; } = "";
            public string RunServerFlags { get; set; } = "";
            public string JavaPath { get; set; } = "";
            public string RconHost { get; set; } = "127.0.0.1";
            public int RconPort { get; set; }
            public string RconPassword { get; set; } = "";
            public string ManagementHost { get; set; } = "localhost";
            public int ManagementPort { get; set; }
            public string ManagementSecret { get; set; } = "";
            public bool ManagementTlsEnabled { get; set; }
            public bool AutoRestart { get; set; }
            public int AutoRestartMaxRetries { get; set; } = 3;
            public bool IncludeFiles { get; set; }
            public int FileCount { get; set; }
            public long SizeBytes { get; set; }
        }

        private class ProjectInfoDto
        {
            public bool IncludeConfig { get; set; }
            public List<string> Instances { get; set; } = new();
            public bool IncludeInstanceFiles { get; set; }
            public bool IncludeProjectFiles { get; set; }
        }
    }
}
