using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RtCli.Grpc;
using RtPanel.Services;

namespace RtPanel.Controllers
{
    /// <summary>包管理器: 制作/浏览/编辑/导入包(实际操作由 RtCli 完成)</summary>
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class PackagesController : ControllerBase
    {
        private readonly RtCliClientService _client;

        public PackagesController(RtCliClientService client)
        {
            _client = client;
        }

        private IActionResult Offline() => Ok(new { success = false, message = "未连接到服务器" });

        public class CreatePackagePayload
        {
            public string Type { get; set; } = "instance";
            public string InstanceId { get; set; } = "";
            public bool IncludeFiles { get; set; } = true;
            public List<string> InstanceIds { get; set; } = new();
            public bool IncludeConfig { get; set; } = true;
            public bool IncludeProjectFiles { get; set; }
            public string Name { get; set; } = "";
            public string Version { get; set; } = "1.0.0";
            public string Description { get; set; } = "";
            public string Author { get; set; } = "";
            public string BlankId { get; set; } = "";
            public string BlankName { get; set; } = "";
            public string WorkPath { get; set; } = "";
            public string JavaPath { get; set; } = "";
            public string RunFlags { get; set; } = "";
            public string AnalyzerMode { get; set; } = "RM";
            public int RconPort { get; set; } = 25575;
            public string RconPassword { get; set; } = "";
            public int ManagementPort { get; set; }
            public string ManagementSecret { get; set; } = "";
            public bool AutoRestart { get; set; }
        }

        public class PackageNamePayload
        {
            public string FileName { get; set; } = "";
        }

        public class WorkspacePayload
        {
            public string WorkspaceId { get; set; } = "";
        }

        public class DeleteEntryPayload
        {
            public string WorkspaceId { get; set; } = "";
            public string Path { get; set; } = "";
            public bool Recursive { get; set; }
        }

        public class RenameEntryPayload
        {
            public string WorkspaceId { get; set; } = "";
            public string Path { get; set; } = "";
            public string NewName { get; set; } = "";
        }

        public class TextPayload
        {
            public string WorkspaceId { get; set; } = "";
            public string Path { get; set; } = "";
            public string Content { get; set; } = "";
        }

        public class SavePackagePayload
        {
            public string WorkspaceId { get; set; } = "";
            public string FileName { get; set; } = "";
        }

        [HttpGet("list")]
        public async Task<IActionResult> List()
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.ListPackagesAsync();
            if (resp == null) return Ok(new { success = false, message = "请求失败" });
            return Ok(new
            {
                success = true,
                entries = resp.Entries.Select(e => new
                {
                    name = e.Name,
                    isDir = e.IsDir,
                    type = e.Type,
                    displayName = e.DisplayName,
                    description = e.Description,
                    size = e.SizeBytes,
                    modifiedAt = e.ModifiedAt
                })
            });
        }

        [HttpGet("instances")]
        public async Task<IActionResult> Instances()
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.GetInstanceListAsync();
            if (resp == null) return Ok(new { success = false, message = "请求失败" });
            return Ok(new
            {
                success = true,
                instances = resp.Instances.Select(i => new
                {
                    id = i.Id,
                    identifier = i.Identifier,
                    name = string.IsNullOrEmpty(i.Name) ? i.Identifier : i.Name,
                    analyzerMode = i.AnalyzerMode,
                    workPath = i.WorkPath
                })
            });
        }

        [HttpPost("create")]
        public async Task<IActionResult> Create([FromBody] CreatePackagePayload payload)
        {
            if (!_client.IsConnected) return Offline();
            if (payload == null) return Ok(new { success = false, message = "参数无效" });

            var resp = await _client.CreatePackageAsync(new CreatePackageRequest
            {
                Type = payload.Type ?? "instance",
                InstanceId = payload.InstanceId ?? "",
                IncludeFiles = payload.IncludeFiles,
                InstanceIds = { payload.InstanceIds ?? new List<string>() },
                IncludeConfig = payload.IncludeConfig,
                IncludeProjectFiles = payload.IncludeProjectFiles,
                Name = payload.Name ?? "",
                Version = payload.Version ?? "1.0.0",
                Description = payload.Description ?? "",
                Author = payload.Author ?? "",
                BlankId = payload.BlankId ?? "",
                BlankName = payload.BlankName ?? "",
                WorkPath = payload.WorkPath ?? "",
                JavaPath = payload.JavaPath ?? "",
                RunFlags = payload.RunFlags ?? "",
                AnalyzerMode = payload.AnalyzerMode ?? "RM",
                RconPort = payload.RconPort,
                RconPassword = payload.RconPassword ?? "",
                ManagementPort = payload.ManagementPort,
                ManagementSecret = payload.ManagementSecret ?? "",
                AutoRestart = payload.AutoRestart
            });
            if (resp == null) return Ok(new { success = false, message = "制作请求失败" });
            return Ok(new { success = resp.Success, message = resp.Message, fileName = resp.FileName });
        }

        [HttpPost("open")]
        public async Task<IActionResult> Open([FromBody] PackageNamePayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.OpenPackageEditorAsync(payload?.FileName ?? "");
            if (resp == null) return Ok(new { success = false, message = "打开包失败" });
            return Ok(new
            {
                success = resp.Success,
                message = resp.Message,
                workspaceId = resp.WorkspaceId,
                fileName = resp.FileName,
                entries = resp.Entries.Select(ToEntry)
            });
        }

        [HttpGet("dir")]
        public async Task<IActionResult> Dir(string workspaceId, string? path)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.ListPackageDirAsync(workspaceId ?? "", path ?? "");
            if (resp == null) return Ok(new { success = false, message = "读取目录失败" });
            return Ok(new { success = resp.Success, message = resp.Message, entries = resp.Entries.Select(ToEntry) });
        }

        [HttpGet("download")]
        public async Task<IActionResult> Download(string workspaceId, string path)
        {
            if (!_client.IsConnected) return Offline();
            using var ms = new MemoryStream();
            var ok = await _client.DownloadPackageFileAsync(workspaceId ?? "", path ?? "", ms);
            if (!ok) return Ok(new { success = false, message = "下载失败" });
            var name = Path.GetFileName((path ?? "").Replace('\\', '/'));
            return File(ms.ToArray(), "application/octet-stream", string.IsNullOrWhiteSpace(name) ? "download.bin" : name);
        }

        [HttpPost("upload")]
        [RequestSizeLimit(2L * 1024 * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 2L * 1024 * 1024 * 1024)]
        public async Task<IActionResult> Upload([FromForm] string workspaceId, [FromForm] string? path, IFormFile file)
        {
            if (!_client.IsConnected) return Offline();
            if (file == null || file.Length == 0) return Ok(new { success = false, message = "未选择文件" });

            var fileName = Path.GetFileName((file.FileName ?? "").Replace('\\', '/'));
            if (string.IsNullOrWhiteSpace(fileName)) return Ok(new { success = false, message = "非法文件名" });
            var relPath = string.IsNullOrWhiteSpace(path) ? fileName : $"{path.Trim().Replace('\\', '/').Trim('/')}/{fileName}";

            const int chunkSize = 1024 * 1024;
            var buffer = new byte[chunkSize];
            long offset = 0;
            await using var stream = file.OpenReadStream();
            while (true)
            {
                int read = 0;
                while (read < chunkSize)
                {
                    var n = await stream.ReadAsync(buffer, read, chunkSize - read);
                    if (n == 0) break;
                    read += n;
                }
                var final = read < chunkSize;
                var resp = await _client.UploadPackageFileChunkAsync(workspaceId ?? "", relPath, offset, buffer[..read], final);
                if (resp == null) return Ok(new { success = false, message = "上传请求失败" });
                if (!resp.Success) return Ok(new { success = false, message = resp.Message });
                offset += read;
                if (final) break;
            }
            return Ok(new { success = true, message = "已上传: " + fileName });
        }

        public class CreateEntryPayload
        {
            public string WorkspaceId { get; set; } = "";
            public string Path { get; set; } = "";
            public bool IsDir { get; set; }
        }

        [HttpPost("entry")]
        public async Task<IActionResult> CreateEntry([FromBody] CreateEntryPayload payload)
        {
            if (!_client.IsConnected) return Offline();
            if (payload == null || string.IsNullOrWhiteSpace(payload.Path))
                return Ok(new { success = false, message = "名称不能为空" });
            var resp = await _client.CreatePackageEntryAsync(payload.WorkspaceId ?? "", payload.Path ?? "", payload.IsDir);
            if (resp == null) return Ok(new { success = false, message = "新建失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        [HttpPost("delete")]
        public async Task<IActionResult> Delete([FromBody] DeleteEntryPayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.DeletePackageEntryAsync(payload?.WorkspaceId ?? "", payload?.Path ?? "", payload?.Recursive ?? false);
            if (resp == null) return Ok(new { success = false, message = "删除失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        [HttpPost("rename")]
        public async Task<IActionResult> Rename([FromBody] RenameEntryPayload payload)
        {
            if (!_client.IsConnected) return Offline();
            if (payload == null || string.IsNullOrWhiteSpace(payload.NewName))
                return Ok(new { success = false, message = "新名称不能为空" });

            var path = (payload.Path ?? "").Replace('\\', '/').Trim('/');
            var parent = path.Contains('/') ? path[..path.LastIndexOf('/')] : "";
            var target = string.IsNullOrEmpty(parent) ? payload.NewName.Trim() : parent + "/" + payload.NewName.Trim();
            var resp = await _client.RenamePackageEntryAsync(payload.WorkspaceId ?? "", path, target);
            if (resp == null) return Ok(new { success = false, message = "重命名失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        [HttpGet("text")]
        public async Task<IActionResult> ReadText(string workspaceId, string path)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.ReadPackageTextFileAsync(workspaceId ?? "", path ?? "");
            if (resp == null) return Ok(new { success = false, message = "读取失败" });
            return Ok(new { success = resp.Success, message = resp.Message, content = resp.Content, size = resp.SizeBytes });
        }

        [HttpPost("text")]
        public async Task<IActionResult> WriteText([FromBody] TextPayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.WritePackageTextFileAsync(payload?.WorkspaceId ?? "", payload?.Path ?? "", payload?.Content ?? "");
            if (resp == null) return Ok(new { success = false, message = "保存失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        [HttpPost("save")]
        public async Task<IActionResult> Save([FromBody] SavePackagePayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.SavePackageEditorAsync(payload?.WorkspaceId ?? "", payload?.FileName ?? "");
            if (resp == null) return Ok(new { success = false, message = "保存包失败" });
            return Ok(new { success = resp.Success, message = resp.Message, fileName = resp.FileName });
        }

        [HttpPost("close")]
        public async Task<IActionResult> Close([FromBody] WorkspacePayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.ClosePackageEditorAsync(payload?.WorkspaceId ?? "");
            if (resp == null) return Ok(new { success = false, message = "关闭失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        [HttpPost("importStored")]
        public async Task<IActionResult> ImportStored([FromBody] PackageNamePayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.ImportStoredPackageAsync(payload?.FileName ?? "");
            if (resp == null) return Ok(new { success = false, message = "导入失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        [HttpPost("deleteStored")]
        public async Task<IActionResult> DeleteStored([FromBody] PackageNamePayload payload)
        {
            if (!_client.IsConnected) return Offline();
            var resp = await _client.DeleteStoredPackageAsync(payload?.FileName ?? "");
            if (resp == null) return Ok(new { success = false, message = "删除失败" });
            return Ok(new { success = resp.Success, message = resp.Message });
        }

        private static object ToEntry(DirEntry e) => new
        {
            name = e.Name,
            isDir = e.IsDir,
            size = e.SizeBytes,
            modifiedAt = e.ModifiedAt
        };
    }
}
