using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace RtCli.Modules.Function.PackageTools
{
    public class BuildResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public string OutputPath { get; set; } = "";
        public int FileCount { get; set; }
        public long SizeBytes { get; set; }
    }

    /// <summary>组装结果: 内容先落在暂存目录, 供确认/增删后再输出</summary>
    public class StageResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public string StageDir { get; set; } = "";
        public PackageManifest? Manifest { get; set; }
        /// <summary>内容文件数(不含清单文件)</summary>
        public int FileCount { get; set; }
        public long SizeBytes { get; set; }
    }

    public class InstancePackageRequest
    {
        public RtCliProject Project { get; set; } = null!;
        public RtCliInstanceInfo Instance { get; set; } = null!;
        public bool IncludeFiles { get; set; } = true;
        public string Name { get; set; } = "";
        public string Version { get; set; } = "1.0.0";
        public string Description { get; set; } = "";
        public string Author { get; set; } = "";
    }

    public class ProjectPackageRequest
    {
        public RtCliProject Project { get; set; } = null!;
        public List<string> InstanceIds { get; set; } = new();
        public bool IncludeConfig { get; set; } = true;
        public bool IncludeInstanceFiles { get; set; } = true;
        public bool IncludeProjectFiles { get; set; }
        public string Name { get; set; } = "";
        public string Version { get; set; } = "1.0.0";
        public string Description { get; set; } = "";
        public string Author { get; set; } = "";
    }

    /// <summary>包构建: 先在临时目录组装标准结构, 再输出为 zip 或目录</summary>
    public static class PackageBuilder
    {
        /// <summary>项目本体打包时跳过的顶层目录</summary>
        private static readonly string[] SkipRootDirs = { "Content", "bin", "obj", "packages", ".vs", ".git" };
        /// <summary>Content 下不进入项目本体的目录(用户数据/日志)</summary>
        private static readonly string[] SkipContentDirs = { "Data", "Logs", "backup" };

        /// <summary>把实例包内容组装到暂存目录(供确认/增删后再输出)</summary>
        public static StageResult BuildInstanceStage(InstancePackageRequest req, Action<string>? log = null)
        {
            var stage = NewStageDir();
            try
            {
                log?.Invoke($"正在收集实例 {req.Instance.Id} 的配置...");
                var info = req.Instance;
                int files = 0;
                long size = 0;

                var instanceDir = Path.Combine(stage, PackageSpec.InstanceDir);
                if (req.IncludeFiles && info.WorkPathExists)
                {
                    log?.Invoke($"正在复制工作目录: {info.FullWorkPath}");
                    CopyDirectory(info.FullWorkPath, instanceDir, (n, bytes) =>
                    {
                        files = n;
                        size = bytes;
                        if (n % 200 == 0) log?.Invoke($"已复制 {n} 个文件 ({FormatSize(bytes)})");
                    });
                    log?.Invoke($"工作目录复制完成: {files} 个文件, {FormatSize(size)}");
                }
                else if (req.IncludeFiles)
                {
                    log?.Invoke("警告: 实例工作目录不存在, 将只打包配置");
                }

                var manifest = new PackageManifest
                {
                    Type = PackageTypes.Instance,
                    Name = string.IsNullOrWhiteSpace(req.Name) ? info.ServerName : req.Name.Trim(),
                    Description = req.Description,
                    Version = req.Version,
                    Author = req.Author,
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Instance = new InstancePackageInfo
                    {
                        Id = info.Id,
                        ServerName = info.ServerName,
                        AnalyzerMode = info.AnalyzerMode,
                        WorkPath = req.Project.ToRelative(info.FullWorkPath),
                        RunServerFlags = info.RunServerFlags,
                        JavaPath = info.JavaPath,
                        RconHost = info.RconHost,
                        RconPort = info.RconPort,
                        RconPassword = info.RconPassword,
                        ManagementHost = info.ManagementHost,
                        ManagementPort = info.ManagementPort,
                        ManagementSecret = info.ManagementSecret,
                        ManagementTlsEnabled = info.ManagementTlsEnabled,
                        AutoRestart = info.AutoRestart,
                        AutoRestartMaxRetries = info.AutoRestartMaxRetries,
                        IncludeFiles = req.IncludeFiles && info.WorkPathExists,
                        FileCount = files,
                        SizeBytes = size
                    }
                };
                PackageSpec.WriteManifest(manifest, stage);

                var (payloadFiles, payloadSize) = PayloadStats(stage);
                return new StageResult
                {
                    Success = true,
                    StageDir = stage,
                    Manifest = manifest,
                    FileCount = payloadFiles,
                    SizeBytes = payloadSize,
                    Message = "包内容已准备"
                };
            }
            catch (Exception ex)
            {
                PackageArchive.TryDeleteDir(stage);
                return new StageResult { Success = false, Message = "生成失败: " + ex.Message };
            }
        }

        /// <summary>空白实例包: 只写实例配置, 随后可在确认步骤向 instance/ 添加服务端文件</summary>
        public static StageResult BuildBlankInstanceStage(InstancePackageInfo info, string name, string version,
            string description, string author, bool writeServerProperties = true, bool agreeEula = true,
            Action<string>? log = null)
        {
            var stage = NewStageDir();
            try
            {
                log?.Invoke($"正在创建空白实例: {info.Id}");
                var instanceDir = Path.Combine(stage, PackageSpec.InstanceDir);
                Directory.CreateDirectory(instanceDir);

                if (writeServerProperties)
                {
                    var propsPath = Path.Combine(instanceDir, "server.properties");
                    File.WriteAllText(propsPath, BuildServerProperties(info));
                    log?.Invoke("已生成 server.properties (管理协议/RCON 设置)");
                }
                if (agreeEula)
                {
                    File.WriteAllText(Path.Combine(instanceDir, "eula.txt"),
                        "# Generated by RutCitrus" + Environment.NewLine + "eula=true" + Environment.NewLine);
                    log?.Invoke("已生成 eula.txt (eula=true)");
                }

                var manifest = new PackageManifest
                {
                    Type = PackageTypes.Instance,
                    Name = string.IsNullOrWhiteSpace(name) ? info.Id + " 空白实例包" : name.Trim(),
                    Description = description,
                    Version = version,
                    Author = author,
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Instance = info
                };
                PackageSpec.WriteManifest(manifest, stage);

                return new StageResult
                {
                    Success = true,
                    StageDir = stage,
                    Manifest = manifest,
                    FileCount = 0,
                    SizeBytes = 0,
                    Message = "空白实例包已准备"
                };
            }
            catch (Exception ex)
            {
                PackageArchive.TryDeleteDir(stage);
                return new StageResult { Success = false, Message = "生成失败: " + ex.Message };
            }
        }

        /// <summary>生成可让服务端直接启动的 server.properties(按运行模式写入管理协议/RCON 设置)</summary>
        private static string BuildServerProperties(InstancePackageInfo info)
        {
            var sb = new StringBuilder();
            sb.AppendLine("# Generated by RutCitrus");
            if (string.Equals(info.AnalyzerMode, "RM", StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendLine("management-server-enabled=true");
                sb.AppendLine("management-server-port=" + Math.Max(0, info.ManagementPort));
                if (!string.IsNullOrWhiteSpace(info.ManagementSecret))
                    sb.AppendLine("management-server-secret=" + info.ManagementSecret.Trim());
            }
            if (info.RconPort > 0 && !string.IsNullOrWhiteSpace(info.RconPassword))
            {
                sb.AppendLine("enable-rcon=true");
                sb.AppendLine("rcon.port=" + info.RconPort);
                sb.AppendLine("rcon.password=" + info.RconPassword.Trim());
            }
            return sb.ToString();
        }

        /// <summary>把暂存目录输出为 zip 或目录(输出前按实际内容刷新清单统计)</summary>
        public static BuildResult EmitStage(string stageDir, string outputPath, bool asZip, string packageName,
            Action<string>? log = null)
        {
            try
            {
                var manifest = PackageSpec.ReadManifestFromDir(stageDir);
                if (manifest.Type == PackageTypes.Instance && manifest.Instance != null)
                {
                    var instanceDir = Path.Combine(stageDir, PackageSpec.InstanceDir);
                    manifest.Instance.FileCount = PackageArchive.CountFiles(instanceDir);
                    manifest.Instance.SizeBytes = PackageArchive.SizeOf(instanceDir);
                    manifest.Instance.IncludeFiles = manifest.Instance.FileCount > 0;
                }
                else if (manifest.Project != null)
                {
                    manifest.Project.FileCount = PackageArchive.CountFiles(stageDir);
                    manifest.Project.SizeBytes = PackageArchive.SizeOf(stageDir);
                }
                PackageSpec.WriteManifest(manifest, stageDir);

                var files = PackageArchive.CountFiles(stageDir);
                var size = PackageArchive.SizeOf(stageDir);
                var output = Emit(stageDir, outputPath, asZip, packageName, log);
                return new BuildResult
                {
                    Success = true,
                    OutputPath = output,
                    FileCount = files,
                    SizeBytes = size,
                    Message = $"包已生成: {output}"
                };
            }
            catch (Exception ex)
            {
                return new BuildResult { Success = false, Message = "输出失败: " + ex.Message };
            }
        }

        /// <summary>把全项目包内容组装到暂存目录(供确认/增删后再输出)</summary>
        public static StageResult BuildProjectStage(ProjectPackageRequest req, Action<string>? log = null)
        {
            var stage = NewStageDir();
            try
            {
                var projectDir = Path.Combine(stage, PackageSpec.ProjectDir);
                Directory.CreateDirectory(projectDir);
                var selected = req.Project.Instances.Where(i => req.InstanceIds.Contains(i.Id)).ToList();
                var packedWorkPaths = new List<string>();

                // 1) 配置文件 + 面板设置
                if (req.IncludeConfig)
                {
                    var dataSrc = Path.Combine(req.Project.Root, "Content", "Data");
                    var dataDst = Path.Combine(projectDir, "Content", "Data");
                    log?.Invoke("正在收集配置文件(含面板设置)...");
                    CopyDirectoryFiltered(dataSrc, dataDst, IsConfigFile);
                }

                // 2) 实例工作目录
                if (req.IncludeInstanceFiles)
                {
                    foreach (var inst in selected)
                    {
                        if (!inst.WorkPathExists)
                        {
                            log?.Invoke($"跳过 {inst.Id}: 工作目录不存在");
                            continue;
                        }
                        var rel = req.Project.ToRelative(inst.FullWorkPath).Replace('/', Path.DirectorySeparatorChar);
                        if (Path.IsPathRooted(rel))
                            rel = Path.Combine("Content", "Servers", inst.Id); // 根目录之外的实例收进默认位置
                        var dst = Path.Combine(projectDir, rel);
                        if (Path.GetFullPath(dst).TrimEnd(Path.DirectorySeparatorChar)
                            .Equals(Path.GetFullPath(projectDir).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                            continue; // 工作目录就是项目根, 跳过避免递归
                        log?.Invoke($"正在打包实例文件: {inst.Id} ({inst.FileCount} 个文件)");
                        CopyDirectory(inst.FullWorkPath, dst, null);
                        packedWorkPaths.Add(Path.GetFullPath(inst.FullWorkPath));
                    }
                }

                // 3) 项目本体文件(程序与扩展等)
                if (req.IncludeProjectFiles)
                {
                    log?.Invoke("正在收集项目本体文件...");
                    CopyProjectBody(req.Project.Root, projectDir, packedWorkPaths, log);
                }

                var manifest = new PackageManifest
                {
                    Type = PackageTypes.Project,
                    Name = string.IsNullOrWhiteSpace(req.Name) ? "RtCli 全项目包" : req.Name.Trim(),
                    Description = req.Description,
                    Version = req.Version,
                    Author = req.Author,
                    CreatedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    Project = new ProjectPackageInfo
                    {
                        IncludeConfig = req.IncludeConfig,
                        IncludeInstanceFiles = req.IncludeInstanceFiles,
                        IncludeProjectFiles = req.IncludeProjectFiles,
                        Instances = selected.Select(i => i.Id).ToList()
                    }
                };

                var fileCount = PackageArchive.CountFiles(stage);
                var size = PackageArchive.SizeOf(stage);
                manifest.Project.FileCount = fileCount;
                manifest.Project.SizeBytes = size;
                PackageSpec.WriteManifest(manifest, stage);

                var (payloadFiles, payloadSize) = PayloadStats(stage);
                log?.Invoke($"共 {payloadFiles} 个文件, {FormatSize(payloadSize)}");
                return new StageResult
                {
                    Success = true,
                    StageDir = stage,
                    Manifest = manifest,
                    FileCount = payloadFiles,
                    SizeBytes = payloadSize,
                    Message = "包内容已准备"
                };
            }
            catch (Exception ex)
            {
                PackageArchive.TryDeleteDir(stage);
                return new StageResult { Success = false, Message = "生成失败: " + ex.Message };
            }
        }

        /// <summary>内容文件统计(不含清单文件)</summary>
        private static (int Files, long Size) PayloadStats(string stage)
        {
            var files = PackageArchive.CountFiles(stage);
            var size = PackageArchive.SizeOf(stage);
            var manifest = Path.Combine(stage, PackageSpec.ManifestFileName);
            if (File.Exists(manifest))
            {
                files--;
                size -= new FileInfo(manifest).Length;
            }
            return (Math.Max(0, files), Math.Max(0, size));
        }

        // ===== 输出 =====
        private static string Emit(string stage, string outputPath, bool asZip, string packageName, Action<string>? log)
        {
            if (string.IsNullOrWhiteSpace(outputPath))
                throw new ArgumentException("请指定输出位置");

            if (asZip)
            {
                var zipPath = outputPath;
                if (Directory.Exists(zipPath)) // 用户只选了目录
                    zipPath = Path.Combine(zipPath, SafeFileName(packageName) + ".zip");
                if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                    zipPath += ".zip";
                log?.Invoke($"正在压缩: {zipPath}");
                PackageArchive.ZipDirectory(stage, zipPath, n =>
                {
                    if (n % 200 == 0) log?.Invoke($"已写入 {n} 个条目");
                });
                return zipPath;
            }

            // 目录输出: 在目标目录下生成子目录
            var target = Path.Combine(outputPath, SafeFileName(packageName));
            if (Directory.Exists(target) || File.Exists(target))
                target = Path.Combine(outputPath, SafeFileName(packageName) + "-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
            log?.Invoke($"正在写入目录: {target}");
            CopyDirectory(stage, target, null);
            return target;
        }

        // ===== 复制 =====
        public static void CopyDirectory(string sourceDir, string destDir, Action<int, long>? progress)
        {
            if (!Directory.Exists(sourceDir)) return;
            Directory.CreateDirectory(destDir);
            int count = 0;
            long bytes = 0;

            foreach (var dir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, dir);
                Directory.CreateDirectory(Path.Combine(destDir, rel));
            }

            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file);
                var dst = Path.Combine(destDir, rel);
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, overwrite: true);
                count++;
                bytes += new FileInfo(file).Length;
                progress?.Invoke(count, bytes);
            }
        }

        private static void CopyDirectoryFiltered(string sourceDir, string destDir, Func<string, bool> filter)
        {
            if (!Directory.Exists(sourceDir)) return;
            foreach (var file in Directory.EnumerateFiles(sourceDir, "*", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
                if (!filter(rel)) continue;
                var dst = Path.Combine(destDir, rel.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
                File.Copy(file, dst, overwrite: true);
            }
        }

        /// <summary>配置文件过滤: 排除备份/损坏现场/实例备份目录/机器相关的 TLS 证书</summary>
        private static bool IsConfigFile(string rel)
        {
            var lower = rel.ToLowerInvariant();
            if (lower.Contains(".corrupt-")) return false;
            if (lower.EndsWith(".bak") || lower.EndsWith(".tmp")) return false;
            // 机器身份证书不进包, 由目标机器自行生成
            if (lower.EndsWith("grpc_cert.pem") || lower.EndsWith("grpc_key.pem")) return false;

            foreach (var seg in rel.Split('/'))
            {
                if (seg.Length == 0) continue;
                if (seg.StartsWith(".")) return false;                 // .import_backup_* 等隐藏目录
                if (seg.StartsWith("backup", StringComparison.OrdinalIgnoreCase)) return false;
                if (seg.Equals("instance_backup", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return true;
        }

        /// <summary>复制项目本体: 顶层文件 + Content 下非用户数据目录, 跳过 bin/obj 与实例工作目录</summary>
        private static void CopyProjectBody(string root, string destProjectDir, List<string> packedWorkPaths, Action<string>? log)
        {
            foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.TopDirectoryOnly))
            {
                var dst = Path.Combine(destProjectDir, Path.GetFileName(file));
                if (File.Exists(dst)) continue; // 已由配置/实例部分写入
                File.Copy(file, dst, overwrite: true);
            }

            var contentSrc = Path.Combine(root, "Content");
            if (Directory.Exists(contentSrc))
            {
                foreach (var dir in Directory.EnumerateDirectories(contentSrc, "*", SearchOption.TopDirectoryOnly))
                {
                    if (SkipContentDirs.Contains(Path.GetFileName(dir), StringComparer.OrdinalIgnoreCase)) continue;
                    var dst = Path.Combine(destProjectDir, "Content", Path.GetFileName(dir));
                    CopyDirectory(dir, dst, null);
                }
                foreach (var file in Directory.EnumerateFiles(contentSrc, "*", SearchOption.TopDirectoryOnly))
                {
                    var dst = Path.Combine(destProjectDir, "Content", Path.GetFileName(file));
                    if (File.Exists(dst)) continue;
                    File.Copy(file, dst, overwrite: true);
                }
            }

            foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly))
            {
                var name = Path.GetFileName(dir);
                if (SkipRootDirs.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
                var full = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
                if (packedWorkPaths.Any(w => w.Equals(full, StringComparison.OrdinalIgnoreCase))) continue; // 实例目录已单独打包
                var dst = Path.Combine(destProjectDir, name);
                CopyDirectory(dir, dst, null);
            }
        }

        private static string NewStageDir()
        {
            var dir = Path.Combine(Path.GetTempPath(), "rtpkg_build_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static string SafeFileName(string name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            var clean = new string(name.Where(c => !invalid.Contains(c)).ToArray()).Trim();
            return string.IsNullOrEmpty(clean) ? "package" : clean;
        }

        public static string FormatSize(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB" };
            double v = bytes;
            int u = 0;
            while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
            return u == 0 ? $"{bytes} B" : $"{v:0.##} {units[u]}";
        }
    }
}
