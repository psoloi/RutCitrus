using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace RtCli.Modules.Function.PackageTools
{
    /// <summary>zip 读写与安全解压</summary>
    public static class PackageArchive
    {
        /// <summary>把目录压缩为 zip(条目使用正斜杠相对路径)</summary>
        public static void ZipDirectory(string sourceDir, string zipPath, Action<int>? onFiles = null)
        {
            var dir = new DirectoryInfo(sourceDir);
            if (!dir.Exists) throw new DirectoryNotFoundException($"目录不存在: {sourceDir}");

            var parent = Path.GetDirectoryName(Path.GetFullPath(zipPath));
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            if (File.Exists(zipPath)) File.Delete(zipPath);

            var files = dir.GetFiles("*", SearchOption.AllDirectories);
            using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
            int count = 0;
            foreach (var file in files)
            {
                var rel = Path.GetRelativePath(dir.FullName, file.FullName).Replace('\\', '/');
                zip.CreateEntryFromFile(file.FullName, rel, CompressionLevel.Optimal);
                onFiles?.Invoke(++count);
            }
        }

        /// <summary>解压到临时目录并返回路径(调用方负责清理)</summary>
        public static string ExtractToTemp(string zipPath)
        {
            var dir = Path.Combine(Path.GetTempPath(), "rtpkg_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            ExtractTo(zipPath, dir);
            return dir;
        }

        /// <summary>安全解压: 拒绝跳出目标目录的条目(防 zip-slip)</summary>
        public static void ExtractTo(string zipPath, string targetDir)
        {
            var fullTarget = Path.GetFullPath(targetDir);
            Directory.CreateDirectory(fullTarget);

            using var zip = ZipFile.OpenRead(zipPath);
            foreach (var entry in zip.Entries)
            {
                if (string.IsNullOrEmpty(entry.Name)) continue; // 目录条目

                var destPath = Path.GetFullPath(Path.Combine(fullTarget, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!destPath.StartsWith(fullTarget, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"包内条目路径非法: {entry.FullName}");

                Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                entry.ExtractToFile(destPath, overwrite: true);
            }
        }

        public static void TryDeleteDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch { /* 临时目录清理失败不影响主流程 */ }
        }

        /// <summary>判断路径是否在一个目录内(用于计算相对路径)</summary>
        public static bool IsUnder(string path, string root)
        {
            var p = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
            var r = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            return p.Equals(r, StringComparison.OrdinalIgnoreCase)
                || p.StartsWith(r + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>目录内文件数</summary>
        public static int CountFiles(string dir)
        {
            if (!Directory.Exists(dir)) return 0;
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Count();
        }

        /// <summary>目录内文件总字节数</summary>
        public static long SizeOf(string dir)
        {
            if (!Directory.Exists(dir)) return 0;
            return Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Sum(f => new FileInfo(f).Length);
        }
    }
}
