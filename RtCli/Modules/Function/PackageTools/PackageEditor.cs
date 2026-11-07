using System;
using System.IO;
using System.Linq;

namespace RtCli.Modules.Function.PackageTools
{
    public class ImportResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = "";
        public int FileCount { get; set; }
        public string BackupPath { get; set; } = "";
    }

    /// <summary>包的编辑与导入</summary>
    public static class PackageEditor
    {
        /// <summary>打开包并建立可编辑的工作副本(临时目录); 原始包/目录不会被修改</summary>
        public static (PackageManifest Manifest, string WorkingDir, int FileCount, long SizeBytes) OpenWorkingCopy(string path)
        {
            var work = Path.Combine(Path.GetTempPath(), "rtpkg_edit_" + Guid.NewGuid().ToString("N"));
            try
            {
                if (File.Exists(path))
                    PackageArchive.ExtractTo(path, work);
                else if (Directory.Exists(path))
                    PackageBuilder.CopyDirectory(path, work, null);
                else
                    throw new FileNotFoundException($"包不存在: {path}");

                var manifest = PackageSpec.ReadManifestFromDir(work);
                return (manifest, work, PackageArchive.CountFiles(work), PackageArchive.SizeOf(work));
            }
            catch
            {
                PackageArchive.TryDeleteDir(work);
                throw;
            }
        }

        /// <summary>把工作副本(含用户增删)输出为新的 zip 或目录</summary>
        public static BuildResult SaveWorkingCopy(string workDir, PackageManifest edited, string outputPath, bool asZip)
        {
            try
            {
                edited.Normalize();
                PackageSpec.WriteManifest(edited, workDir);

                // 按实际内容刷新统计
                var count = PackageArchive.CountFiles(workDir);
                var size = PackageArchive.SizeOf(workDir);
                if (edited.Type == PackageTypes.Instance && edited.Instance != null)
                {
                    var instanceDir = Path.Combine(workDir, PackageSpec.InstanceDir);
                    edited.Instance.FileCount = PackageArchive.CountFiles(instanceDir);
                    edited.Instance.SizeBytes = PackageArchive.SizeOf(instanceDir);
                    edited.Instance.IncludeFiles = edited.Instance.FileCount > 0;
                    PackageSpec.WriteManifest(edited, workDir);
                }
                else if (edited.Project != null)
                {
                    edited.Project.FileCount = count;
                    edited.Project.SizeBytes = size;
                    PackageSpec.WriteManifest(edited, workDir);
                }

                if (asZip)
                {
                    var zipPath = outputPath;
                    if (Directory.Exists(zipPath))
                        zipPath = Path.Combine(zipPath, edited.Name + ".zip");
                    if (!zipPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        zipPath += ".zip";
                    PackageArchive.ZipDirectory(workDir, zipPath, null);
                    return new BuildResult { Success = true, OutputPath = zipPath, FileCount = count, SizeBytes = size, Message = $"已保存: {zipPath}" };
                }

                var target = Path.Combine(outputPath, edited.Name);
                if (Directory.Exists(target) || File.Exists(target))
                    target = Path.Combine(outputPath, edited.Name + "-" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                PackageBuilder.CopyDirectory(workDir, target, null);
                return new BuildResult { Success = true, OutputPath = target, FileCount = count, SizeBytes = size, Message = $"已保存: {target}" };
            }
            catch (Exception ex)
            {
                return new BuildResult { Success = false, Message = "保存失败: " + ex.Message };
            }
        }

        /// <summary>导入全项目包到指定 RtCli 安装目录(覆盖前自动备份配置文件)</summary>
        public static ImportResult ImportProject(string packagePath, string targetRoot, Action<string>? log = null)
        {
            string? temp = null;
            try
            {
                targetRoot = Path.GetFullPath(targetRoot);
                if (!Directory.Exists(targetRoot))
                    return new ImportResult { Success = false, Message = "目标目录不存在: " + targetRoot };

                var manifest = PackageSpec.ReadManifest(packagePath);
                if (manifest.Type != PackageTypes.Project)
                    return new ImportResult { Success = false, Message = "该包是实例包, 请使用 RtCli 的 ct import 或面板的导入实例" };

                var dir = packagePath;
                if (File.Exists(packagePath))
                {
                    log?.Invoke("正在解压包...");
                    temp = PackageArchive.ExtractToTemp(packagePath);
                    dir = temp;
                }

                var projectDir = Path.Combine(dir, PackageSpec.ProjectDir);
                if (!Directory.Exists(projectDir))
                    return new ImportResult { Success = false, Message = $"包内缺少 {PackageSpec.ProjectDir}/ 目录" };

                // 1) 备份将被覆盖的配置文件
                var backup = Path.Combine(targetRoot, "Content", "Data", ".import_backup_" + DateTime.Now.ToString("yyyyMMddHHmmss"));
                var dataSrc = Path.Combine(projectDir, "Content", "Data");
                if (Directory.Exists(dataSrc))
                {
                    foreach (var file in Directory.EnumerateFiles(dataSrc))
                    {
                        var existing = Path.Combine(targetRoot, "Content", "Data", Path.GetFileName(file));
                        if (!File.Exists(existing)) continue;
                        Directory.CreateDirectory(backup);
                        File.Copy(existing, Path.Combine(backup, Path.GetFileName(existing)), overwrite: true);
                    }
                    if (Directory.Exists(backup))
                        log?.Invoke($"已备份原配置: {backup}");
                }

                // 2) 覆盖写入
                log?.Invoke("正在写入项目文件...");
                PackageBuilder.CopyDirectory(projectDir, targetRoot, (n, bytes) =>
                {
                    if (n % 500 == 0) log?.Invoke($"已写入 {n} 个文件 ({PackageBuilder.FormatSize(bytes)})");
                });

                var count = PackageArchive.CountFiles(projectDir);
                var msg = $"全项目包已导入: {manifest.Name} ({count} 个文件)";
                log?.Invoke(msg);
                return new ImportResult { Success = true, Message = msg, FileCount = count, BackupPath = backup };
            }
            catch (Exception ex)
            {
                return new ImportResult { Success = false, Message = "导入失败: " + ex.Message };
            }
            finally
            {
                if (temp != null) PackageArchive.TryDeleteDir(temp);
            }
        }
    }
}
