using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace RtCli.Modules.Function.PackageTools
{
    /// <summary>包内节点(用于目录树展示)</summary>
    public class PackageTreeNode
    {
        public string Name { get; set; } = "";
        public string FullPath { get; set; } = "";
        public bool IsDirectory { get; set; }
        public long SizeBytes { get; set; }
        /// <summary>相对包根的层级(根为 0)</summary>
        public int Depth { get; set; }
        public List<PackageTreeNode> Children { get; } = new();
    }

    /// <summary>包内容浏览与文件增删(只作用于工作副本/暂存目录, 不会修改来源目录)</summary>
    public static class PackageFiles
    {
        /// <summary>扫描包目录(清单文件不在树中显示, 输出时会重新生成)</summary>
        public static PackageTreeNode Scan(string rootDir)
        {
            var root = new PackageTreeNode
            {
                Name = Path.GetFileName(rootDir.TrimEnd(Path.DirectorySeparatorChar, '/')),
                FullPath = Path.GetFullPath(rootDir),
                IsDirectory = true,
                Depth = 0
            };
            Fill(root);
            return root;
        }

        private static void Fill(PackageTreeNode node)
        {
            var dirs = Directory.EnumerateDirectories(node.FullPath)
                .OrderBy(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase);
            foreach (var dir in dirs)
            {
                var child = new PackageTreeNode
                {
                    Name = Path.GetFileName(dir),
                    FullPath = dir,
                    IsDirectory = true,
                    Depth = node.Depth + 1
                };
                Fill(child);
                node.Children.Add(child);
            }

            var files = Directory.EnumerateFiles(node.FullPath)
                .Where(f => !(node.Depth == 0 && string.Equals(Path.GetFileName(f), PackageSpec.ManifestFileName, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
            {
                node.Children.Add(new PackageTreeNode
                {
                    Name = Path.GetFileName(file),
                    FullPath = file,
                    IsDirectory = false,
                    SizeBytes = new FileInfo(file).Length,
                    Depth = node.Depth + 1
                });
            }
        }

        /// <summary>把外部文件复制到目标目录(同名覆盖), 返回成功数量</summary>
        public static int CopyFilesInto(IEnumerable<string> sourceFiles, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            int count = 0;
            foreach (var file in sourceFiles)
            {
                if (!File.Exists(file)) continue;
                File.Copy(file, Path.Combine(targetDir, Path.GetFileName(file)), overwrite: true);
                count++;
            }
            return count;
        }

        /// <summary>把外部文件夹复制到目标目录下(按原文件夹名), 返回成功数量</summary>
        public static int CopyFoldersInto(IEnumerable<string> sourceDirs, string targetDir)
        {
            Directory.CreateDirectory(targetDir);
            int count = 0;
            foreach (var dir in sourceDirs)
            {
                if (!Directory.Exists(dir)) continue;
                var name = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, '/'));
                if (string.IsNullOrEmpty(name)) continue;
                PackageBuilder.CopyDirectory(dir, Path.Combine(targetDir, name), null);
                count++;
            }
            return count;
        }

        /// <summary>删除节点(文件或文件夹); 拒绝删除包根与清单文件</summary>
        public static (bool Success, string Message) Delete(PackageTreeNode node, string rootDir)
        {
            var root = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(node.FullPath).TrimEnd(Path.DirectorySeparatorChar);
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                return (false, "不能删除包根目录");
            if (full.Equals(Path.Combine(root, PackageSpec.ManifestFileName), StringComparison.OrdinalIgnoreCase))
                return (false, "包清单文件不能删除");
            if (!PackageArchive.IsUnder(full, root))
                return (false, "路径不在包内, 已拒绝删除");

            try
            {
                if (node.IsDirectory) Directory.Delete(full, recursive: true);
                else File.Delete(full);
                return (true, "已删除: " + node.Name);
            }
            catch (Exception ex)
            {
                return (false, "删除失败: " + ex.Message);
            }
        }

        /// <summary>可文本编辑的最大文件体积</summary>
        public const long MaxEditableSize = 2 * 1024 * 1024;

        private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        {
            ".txt", ".md", ".yml", ".yaml", ".json", ".properties", ".ini", ".conf", ".cfg",
            ".toml", ".xml", ".html", ".css", ".js", ".ts", ".sh", ".bat", ".cmd", ".ps1",
            ".log", ".java", ".py", ".env", ".mcmeta", ".list", ".csv"
        };

        /// <summary>是否为可文本编辑的文件</summary>
        public static bool IsTextFile(string path)
        {
            var ext = Path.GetExtension(path);
            if (string.IsNullOrEmpty(ext)) return true; // 无扩展名(如 eula.txt、LICENSE)按文本处理
            return TextExtensions.Contains(ext);
        }

        /// <summary>在目录下新建空文件</summary>
        public static (bool Success, string Message) CreateFile(string parentDir, string name)
        {
            var error = ValidateName(name);
            if (error != null) return (false, error);
            var path = Path.Combine(parentDir, name);
            if (File.Exists(path) || Directory.Exists(path)) return (false, "同名文件或文件夹已存在: " + name);
            try
            {
                File.WriteAllText(path, "");
                return (true, "已新建文件: " + name);
            }
            catch (Exception ex)
            {
                return (false, "新建文件失败: " + ex.Message);
            }
        }

        /// <summary>在目录下新建文件夹</summary>
        public static (bool Success, string Message) CreateFolder(string parentDir, string name)
        {
            var error = ValidateName(name);
            if (error != null) return (false, error);
            var path = Path.Combine(parentDir, name);
            if (File.Exists(path) || Directory.Exists(path)) return (false, "同名文件或文件夹已存在: " + name);
            try
            {
                Directory.CreateDirectory(path);
                return (true, "已新建文件夹: " + name);
            }
            catch (Exception ex)
            {
                return (false, "新建文件夹失败: " + ex.Message);
            }
        }

        /// <summary>重命名包内文件或文件夹</summary>
        public static (bool Success, string Message) Rename(PackageTreeNode node, string newName, string rootDir)
        {
            var error = ValidateName(newName);
            if (error != null) return (false, error);

            var root = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar);
            var full = Path.GetFullPath(node.FullPath).TrimEnd(Path.DirectorySeparatorChar);
            if (full.Equals(root, StringComparison.OrdinalIgnoreCase))
                return (false, "不能重命名包根目录");
            if (!PackageArchive.IsUnder(full, root))
                return (false, "路径不在包内, 已拒绝重命名");
            if (string.Equals(node.Name, newName, StringComparison.Ordinal))
                return (false, "名称未改变");

            var parent = Path.GetDirectoryName(full)!;
            var target = Path.Combine(parent, newName);
            if (File.Exists(target) || Directory.Exists(target))
                return (false, "同名文件或文件夹已存在: " + newName);
            try
            {
                if (node.IsDirectory) Directory.Move(full, target);
                else File.Move(full, target);
                return (true, $"已重命名为: {newName}");
            }
            catch (Exception ex)
            {
                return (false, "重命名失败: " + ex.Message);
            }
        }

        private static string? ValidateName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "名称不能为空";
            if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
                return "名称不能包含路径字符";
            if (name == "." || name == "..") return "名称不合法";
            return null;
        }
    }
}
