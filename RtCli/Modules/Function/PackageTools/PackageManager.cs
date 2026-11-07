using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RtCli.Modules.Function.PackageTools
{
    /// <summary>包管理器: 制作/浏览/编辑/导入 Content/Data/packages 中的包(供面板与 ct 命令使用)</summary>
    public static class PackageManager
    {
        private class Workspace
        {
            public string Id { get; set; } = "";
            public string Root { get; set; } = "";
            public string SourceName { get; set; } = "";
            public PackageManifest Manifest { get; set; } = new();
        }

        private static readonly Dictionary<string, Workspace> Workspaces = new(StringComparer.OrdinalIgnoreCase);
        private static readonly object SyncRoot = new();

        public static string PackagesDir => Path.Combine(Validator.ProgramRoot, "Content", "Data", "packages");

        private static string SafeName(string name)
        {
            var file = Path.GetFileName((name ?? "").Trim());
            if (string.IsNullOrWhiteSpace(file) || file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException("名称不合法");
            return file;
        }

        private static string ResolveStored(string fileName)
        {
            var file = SafeName(fileName);
            var full = Path.GetFullPath(Path.Combine(PackagesDir, file));
            if (!PackageArchive.IsUnder(full, Path.GetFullPath(PackagesDir)))
                throw new InvalidOperationException("非法路径");
            return full;
        }

        /// <summary>列出已制作的包</summary>
        public static List<(string Name, bool IsDir, string Type, string DisplayName, string Description, long SizeBytes, string ModifiedAt)> List()
        {
            var result = new List<(string, bool, string, string, string, long, string)>();
            try
            {
                Directory.CreateDirectory(PackagesDir);
                var paths = Directory.EnumerateFiles(PackagesDir, "*.zip")
                    .Concat(Directory.EnumerateDirectories(PackagesDir))
                    .Where(p => !Path.GetFileName(p).StartsWith("."));
                foreach (var path in paths)
                {
                    var isDir = Directory.Exists(path);
                    string type = "unknown", display = Path.GetFileName(path), desc = "";
                    try
                    {
                        var manifest = PackageSpec.ReadManifest(path);
                        type = manifest.Type;
                        display = string.IsNullOrWhiteSpace(manifest.Name) ? Path.GetFileName(path) : manifest.Name;
                        desc = manifest.Description ?? "";
                    }
                    catch { /* 不是有效包也照常列出 */ }

                    var size = isDir ? PackageArchive.SizeOf(path) : new FileInfo(path).Length;
                    var modified = (isDir ? Directory.GetLastWriteTime(path) : File.GetLastWriteTime(path))
                        .ToString("yyyy-MM-dd HH:mm:ss");
                    result.Add((Path.GetFileName(path), isDir, type, display, desc, size, modified));
                }
            }
            catch { /* 目录不存在等情况返回空列表 */ }
            return result.OrderByDescending(e => e.Item7).ToList();
        }

        /// <summary>制作包: type = instance / project / blank</summary>
        public static (bool Success, string Message, string FileName) Create(
            string type, string instanceId, bool includeFiles, List<string> instanceIds,
            bool includeConfig, bool includeProjectFiles,
            string name, string version, string description, string author,
            InstancePackageInfo? blank)
        {
            Directory.CreateDirectory(PackagesDir);
            StageResult stage;
            try
            {
                var project = RtCliProject.Load(Validator.ProgramRoot);
                switch ((type ?? "").ToLowerInvariant())
                {
                    case "instance":
                    {
                        var inst = project.Instances.FirstOrDefault(i => string.Equals(i.Id, instanceId, StringComparison.OrdinalIgnoreCase));
                        if (inst == null) return (false, "实例不存在: " + instanceId, "");
                        stage = PackageBuilder.BuildInstanceStage(new InstancePackageRequest
                        {
                            Project = project,
                            Instance = inst,
                            IncludeFiles = includeFiles,
                            Name = name,
                            Version = version,
                            Description = description,
                            Author = author
                        });
                        break;
                    }
                    case "project":
                    {
                        stage = PackageBuilder.BuildProjectStage(new ProjectPackageRequest
                        {
                            Project = project,
                            InstanceIds = instanceIds ?? new List<string>(),
                            IncludeConfig = includeConfig,
                            IncludeInstanceFiles = includeFiles,
                            IncludeProjectFiles = includeProjectFiles,
                            Name = name,
                            Version = version,
                            Description = description,
                            Author = author
                        });
                        break;
                    }
                    case "blank":
                    {
                        if (blank == null) return (false, "缺少空白实例参数", "");
                        stage = PackageBuilder.BuildBlankInstanceStage(blank, name, version, description, author,
                            true, true);
                        break;
                    }
                    default:
                        return (false, "未知包类型: " + type, "");
                }
            }
            catch (Exception ex)
            {
                return (false, "制作失败: " + ex.Message, "");
            }

            if (!stage.Success) return (false, stage.Message, "");

            var baseName = string.IsNullOrWhiteSpace(name) ? "package" : name;
            var safe = string.Concat(baseName.Split(Path.GetInvalidFileNameChars())).Trim();
            if (safe.Length == 0) safe = "package";
            var file = $"{safe}-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
            var output = Path.Combine(PackagesDir, file);
            try
            {
                var emit = PackageBuilder.EmitStage(stage.StageDir, output, asZip: true, baseName);
                return (emit.Success, emit.Message, emit.Success ? file : "");
            }
            finally
            {
                PackageArchive.TryDeleteDir(stage.StageDir);
            }
        }

        /// <summary>打开包为可编辑工作副本</summary>
        public static (bool Success, string Message, string WorkspaceId, List<(string Name, bool IsDir, long SizeBytes, string ModifiedAt)> Entries)
            Open(string fileName)
        {
            try
            {
                var path = ResolveStored(fileName);
                if (!File.Exists(path) && !Directory.Exists(path))
                    return (false, "包不存在: " + fileName, "", new List<(string, bool, long, string)>());

                var (manifest, work, _, _) = PackageEditor.OpenWorkingCopy(path);
                var id = Guid.NewGuid().ToString("N");
                lock (SyncRoot)
                {
                    Workspaces[id] = new Workspace { Id = id, Root = work, SourceName = Path.GetFileName(path), Manifest = manifest };
                }
                return (true, "OK", id, ListDir(id, ""));
            }
            catch (Exception ex)
            {
                return (false, "打开包失败: " + ex.Message, "", new List<(string, bool, long, string)>());
            }
        }

        public static (bool Success, string Message) Close(string workspaceId)
        {
            Workspace? ws;
            lock (SyncRoot)
            {
                if (!Workspaces.TryGetValue(workspaceId ?? "", out ws)) return (false, "工作区不存在或已关闭");
                Workspaces.Remove(workspaceId!);
            }
            PackageArchive.TryDeleteDir(ws.Root);
            return (true, "已关闭编辑");
        }

        private static Workspace? Get(string workspaceId)
        {
            lock (SyncRoot)
                return Workspaces.TryGetValue(workspaceId ?? "", out var ws) ? ws : null;
        }

        private static string? ResolvePath(Workspace ws, string? relPath, out string error)
        {
            error = "";
            var rel = (relPath ?? "").Trim().Replace('\\', '/').Trim('/');
            if (rel.Length == 0) return ws.Root;
            var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 0 || parts.Any(p => p == "." || p == ".." || p.EndsWith(":", StringComparison.Ordinal)))
            {
                error = "非法路径";
                return null;
            }
            var full = Path.GetFullPath(Path.Combine(ws.Root, Path.Combine(parts)));
            if (!PackageArchive.IsUnder(full, Path.GetFullPath(ws.Root)))
            {
                error = "非法路径";
                return null;
            }
            return full;
        }

        public static List<(string Name, bool IsDir, long SizeBytes, string ModifiedAt)> ListDir(string workspaceId, string relPath)
        {
            var empty = new List<(string, bool, long, string)>();
            var ws = Get(workspaceId);
            if (ws == null) return empty;
            var dir = ResolvePath(ws, relPath, out _);
            if (dir == null || !Directory.Exists(dir)) return empty;

            var entries = new List<(string Name, bool IsDir, long SizeBytes, string ModifiedAt)>();
            foreach (var d in Directory.GetDirectories(dir))
                entries.Add((Path.GetFileName(d), true, 0, Directory.GetLastWriteTime(d).ToString("yyyy-MM-dd HH:mm:ss")));
            foreach (var f in Directory.GetFiles(dir))
            {
                if (f.EndsWith(".rtupload.tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var fi = new FileInfo(f);
                entries.Add((fi.Name, false, fi.Length, fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")));
            }
            return entries.OrderBy(e => !e.IsDir).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static (bool Success, string Message, string Content, long Size) ReadText(string workspaceId, string relPath)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭", "", 0);
            var path = ResolvePath(ws, relPath, out var err);
            if (path == null) return (false, err, "", 0);
            if (Directory.Exists(path)) return (false, "目标是目录", "", 0);
            if (!File.Exists(path)) return (false, "文件不存在", "", 0);
            var length = new FileInfo(path).Length;
            if (length > PackageFiles.MaxEditableSize)
                return (false, $"文件过大({PackageBuilder.FormatSize(length)}), 超过 {PackageBuilder.FormatSize(PackageFiles.MaxEditableSize)} 无法在线编辑", "", length);
            try
            {
                return (true, "OK", File.ReadAllText(path), length);
            }
            catch (Exception ex)
            {
                return (false, "读取失败: " + ex.Message, "", length);
            }
        }

        public static (bool Success, string Message) WriteText(string workspaceId, string relPath, string content)
        {
            if (string.IsNullOrEmpty(relPath)) return (false, "请选择文件");
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭");
            var path = ResolvePath(ws, relPath, out var err);
            if (path == null) return (false, err);
            if (Directory.Exists(path)) return (false, "目标是目录");
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(path, content ?? "");
                return (true, "已保存");
            }
            catch (Exception ex)
            {
                return (false, "保存失败: " + ex.Message);
            }
        }

        public static (bool Success, string Message) WriteChunk(string workspaceId, string relPath, long offset, byte[] data, bool final)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭");
            var path = ResolvePath(ws, relPath, out var err);
            if (path == null) return (false, err);
            if (Directory.Exists(path)) return (false, "目标路径是目录");

            var temp = path + ".rtupload.tmp";
            try
            {
                if (offset == 0)
                {
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                    using var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                    fs.Write(data ?? Array.Empty<byte>(), 0, data?.Length ?? 0);
                }
                else
                {
                    if (!File.Exists(temp)) return (false, "上传会话丢失, 请重新上传");
                    using var fs = new FileStream(temp, FileMode.Append, FileAccess.Write, FileShare.None);
                    if (fs.Length != offset) return (false, "上传偏移不连续, 请重新上传");
                    fs.Write(data ?? Array.Empty<byte>(), 0, data?.Length ?? 0);
                }

                if (final)
                {
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(temp, path);
                }
                return (true, final ? "上传完成" : "OK");
            }
            catch (Exception ex)
            {
                return (false, "上传失败: " + ex.Message);
            }
        }

        public static (bool Success, string Message) CreateEntry(string workspaceId, string relPath, bool isDir)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭");
            if (string.IsNullOrWhiteSpace(relPath)) return (false, "名称不能为空");
            var path = ResolvePath(ws, relPath, out var err);
            if (path == null) return (false, err);
            if (File.Exists(path) || Directory.Exists(path)) return (false, "同名文件或文件夹已存在");
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                if (isDir) Directory.CreateDirectory(path);
                else File.WriteAllText(path, "");
                return (true, isDir ? "已新建文件夹" : "已新建文件");
            }
            catch (Exception ex)
            {
                return (false, "新建失败: " + ex.Message);
            }
        }

        public static (bool Success, string Message) DeleteEntry(string workspaceId, string relPath, bool recursive)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭");
            var path = ResolvePath(ws, relPath, out var err);
            if (path == null) return (false, err);
            if (string.Equals(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(ws.Root).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                return (false, "不能删除包根目录");
            try
            {
                if (Directory.Exists(path))
                {
                    if (!recursive && Directory.EnumerateFileSystemEntries(path).Any())
                        return (false, "目录不为空");
                    Directory.Delete(path, recursive);
                }
                else if (File.Exists(path)) File.Delete(path);
                else return (false, "条目不存在");
                return (true, "已删除");
            }
            catch (Exception ex)
            {
                return (false, "删除失败: " + ex.Message);
            }
        }

        public static (bool Success, string Message) RenameEntry(string workspaceId, string oldPath, string newPath)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭");
            var src = ResolvePath(ws, oldPath, out var err);
            if (src == null) return (false, err);
            var dst = ResolvePath(ws, newPath, out err);
            if (dst == null) return (false, err);
            if (File.Exists(dst) || Directory.Exists(dst)) return (false, "目标已存在");
            try
            {
                if (Directory.Exists(src)) Directory.Move(src, dst);
                else if (File.Exists(src)) File.Move(src, dst);
                else return (false, "条目不存在");
                return (true, "已重命名");
            }
            catch (Exception ex)
            {
                return (false, "重命名失败: " + ex.Message);
            }
        }

        /// <summary>保存工作副本为 Content/Data/packages 下的新 zip</summary>
        public static (bool Success, string Message, string FileName) Save(string workspaceId, string fileName)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭", "");

            var name = string.IsNullOrWhiteSpace(fileName) ? ws.SourceName : fileName.Trim();
            name = SafeName(name);
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name += ".zip";
            var output = Path.Combine(PackagesDir, name);
            if (File.Exists(output) && string.Equals(name, ws.SourceName, StringComparison.OrdinalIgnoreCase))
            {
                // 覆盖原包: 先输出到临时 zip 再替换(避免压缩过程读写的文件被截断)
                var temp = Path.Combine(PackagesDir, "." + name + "." + Guid.NewGuid().ToString("N") + ".saving.zip");
                var result = PackageEditor.SaveWorkingCopy(ws.Root, ws.Manifest, temp, true);
                if (!result.Success) return (false, result.Message, "");
                try
                {
                    File.Copy(result.OutputPath, output, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); } catch { /* 临时文件清理失败忽略 */ }
                }
                return (true, result.Message, name);
            }
            var saved = PackageEditor.SaveWorkingCopy(ws.Root, ws.Manifest, output, true);
            return (saved.Success, saved.Message, saved.Success ? name : "");
        }

        public static (bool Success, string Message) ImportStored(string fileName)
        {
            try
            {
                var path = ResolveStored(fileName);
                var (ok, msg) = PackageImporter.Import(path);
                return (ok, msg);
            }
            catch (Exception ex)
            {
                return (false, "导入失败: " + ex.Message);
            }
        }

        public static (bool Success, string Message) DeleteStored(string fileName)
        {
            try
            {
                var path = ResolveStored(fileName);
                if (Directory.Exists(path)) Directory.Delete(path, true);
                else if (File.Exists(path)) File.Delete(path);
                else return (false, "包不存在");
                return (true, "已删除");
            }
            catch (Exception ex)
            {
                return (false, "删除失败: " + ex.Message);
            }
        }

        /// <summary>打开工作副本内文件用于流式下载(调用方负责释放)</summary>
        public static (bool Success, string Message, FileStream? Stream, string FileName) OpenForRead(string workspaceId, string relPath)
        {
            var ws = Get(workspaceId);
            if (ws == null) return (false, "工作区不存在或已关闭", null, "");
            var path = ResolvePath(ws, relPath, out var err);
            if (path == null) return (false, err, null, "");
            if (Directory.Exists(path)) return (false, "不能下载目录", null, "");
            if (!File.Exists(path)) return (false, "文件不存在", null, "");
            try
            {
                var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                return (true, "OK", fs, Path.GetFileName(path));
            }
            catch (Exception ex)
            {
                return (false, "打开文件失败: " + ex.Message, null, "");
            }
        }
    }
}
