using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using RtCli.Modules.Function.PackageTools;
using Spectre.Console;

namespace RtCli.Modules.Function
{
    /// <summary>ct package 系列命令的交互向导(制作/列出/导入包)</summary>
    internal static class PackageWizard
    {
        /// <summary>包默认输出目录(按项目根下的约定目录)</summary>
        public static string PackagesDir => Path.Combine(Validator.ProgramRoot, "Content", "Data", "packages");

        public static void ShowHelp()
        {
            Output.Log("  [green]ct package[/] - 打开包制作向导", 1, "Package");
            Output.Log("  [green]ct package create[/] - 同 ct package(直接进入制作向导)", 1, "Package");
            Output.Log("  [green]ct package list[/] - 列出已制作的包", 1, "Package");
            Output.Log("  [green]ct package import <包名|路径>[/] - 导入现有包", 1, "Package");
        }

        /// <summary>制作向导入口</summary>
        public static void RunCreateWizard()
        {
            AnsiConsole.Write(new Rule("[bold]RutCitrus 包制作向导[/]").RuleStyle("grey"));

            var choice = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title("选择要制作的[green]包类型[/]:")
                .AddChoices(
                    "实例包 (单个实例, 可导入为实例)",
                    "全项目包 (配置 + 实例, 可含项目本体)",
                    "空白实例包 (新建实例并生成启动配置)"));

            RtCliProject project;
            try
            {
                project = RtCliProject.Load(Validator.ProgramRoot);
            }
            catch (Exception ex)
            {
                Output.Log("读取 RtCli 项目失败: " + ex.Message, 3, "Package");
                return;
            }

            Directory.CreateDirectory(PackagesDir);

            if (choice.StartsWith("实例包"))
                CreateInstancePackage(project);
            else if (choice.StartsWith("全项目包"))
                CreateProjectPackage(project);
            else
                CreateBlankPackage();
        }

        private static void CreateInstancePackage(RtCliProject project)
        {
            if (project.Instances.Count == 0)
            {
                Output.Log("当前项目没有可用实例, 请先创建实例。", 3, "Package");
                return;
            }

            var instance = AnsiConsole.Prompt(new SelectionPrompt<RtCliInstanceInfo>()
                .Title("选择要打包的[green]实例[/]:")
                .PageSize(12)
                .UseConverter(i => i.ToString())
                .AddChoices(project.Instances));

            var includeFiles = AnsiConsole.Confirm("是否包含实例工作目录文件?", true);
            var name = AskOptional("包名称", instance.Id + " 实例包");
            var version = AskOptional("版本", "1.0.0");
            var description = AskOptional("说明", "");

            var output = AskOutputPath(instance.Id);

            var stage = PackageBuilder.BuildInstanceStage(new InstancePackageRequest
            {
                Project = project,
                Instance = instance,
                IncludeFiles = includeFiles,
                Name = name,
                Version = version,
                Description = description
            }, m => Output.Log(m, 1, "Package"));

            if (!stage.Success)
            {
                Output.Log("制作失败: " + stage.Message, 3, "Package");
                return;
            }
            Emit(stage.StageDir, output, name);
        }

        private static void CreateProjectPackage(RtCliProject project)
        {
            var includeConfig = AnsiConsole.Confirm("包含配置文件与面板设置?", true);
            var includeInstanceFiles = AnsiConsole.Confirm("包含实例工作目录文件?", true);

            var selected = new List<string>();
            if (includeInstanceFiles && project.Instances.Count > 0)
            {
                var prompt = new MultiSelectionPrompt<string>()
                    .Title("选择要包含的[green]实例[/](空格选择, 回车确认):")
                    .PageSize(12)
                    .NotRequired();
                foreach (var inst in project.Instances) prompt.AddChoice(inst.Id);
                selected = AnsiConsole.Prompt(prompt);
            }

            var includeProjectFiles = AnsiConsole.Confirm("包含项目本体文件(RtCli 程序与扩展等)?", false);
            var name = AskOptional("包名称", "RtCli 全项目包");
            var version = AskOptional("版本", "1.0.0");
            var description = AskOptional("说明", "");
            var output = AskOutputPath("project");

            var stage = PackageBuilder.BuildProjectStage(new ProjectPackageRequest
            {
                Project = project,
                InstanceIds = selected,
                IncludeConfig = includeConfig,
                IncludeInstanceFiles = includeInstanceFiles,
                IncludeProjectFiles = includeProjectFiles,
                Name = name,
                Version = version,
                Description = description
            }, m => Output.Log(m, 1, "Package"));

            if (!stage.Success)
            {
                Output.Log("制作失败: " + stage.Message, 3, "Package");
                return;
            }
            Emit(stage.StageDir, output, name);
        }

        private static void CreateBlankPackage()
        {
            var id = AnsiConsole.Ask<string>("实例标识([grey]如 survival[/]):").Trim();
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                Output.Log("实例标识不合法。", 3, "Package");
                return;
            }

            var name = AskOptional("显示名称", id);
            var workPath = AskOptional("工作目录([grey]相对路径, 留空由导入方分配[/])", "");
            var javaPath = AskOptional("Java 路径([grey]留空使用系统 java[/])", "");
            var runFlags = AskOptional("启动参数", "-Xms1024M -Xmx1024M -jar server.jar --nogui");
            var mode = AnsiConsole.Prompt(new SelectionPrompt<string>()
                .Title("运行模式:")
                .AddChoices("RM", "RUN", "RR", "RCON"));
            var rconPort = AnsiConsole.Ask("RCON 端口:", 25575);
            var rconPassword = AskOptional("RCON 密码([grey]留空不启用 RCON[/])", "");
            var mgmtPort = AnsiConsole.Ask("管理协议端口([grey]0 = 自动分配[/]):", 0);
            var mgmtSecret = AskOptional("管理协议密钥([grey]留空由服务端生成[/])", "");
            var autoRestart = AnsiConsole.Confirm("服务端崩溃后自动重启?", false);
            var writeProps = AnsiConsole.Confirm("生成 server.properties(写入管理协议/RCON 设置)?", true);
            var agreeEula = AnsiConsole.Confirm("生成 eula.txt 并同意 EULA?", true);
            var version = AskOptional("版本", "1.0.0");
            var description = AskOptional("说明", "");
            var output = AskOutputPath(id);

            var info = new InstancePackageInfo
            {
                Id = id,
                ServerName = name,
                WorkPath = workPath,
                JavaPath = javaPath,
                RunServerFlags = runFlags,
                AnalyzerMode = mode,
                RconHost = "127.0.0.1",
                RconPort = rconPort,
                RconPassword = rconPassword,
                ManagementHost = "localhost",
                ManagementPort = mgmtPort,
                ManagementSecret = mgmtSecret,
                AutoRestart = autoRestart,
                AutoRestartMaxRetries = 3
            };

            var stage = PackageBuilder.BuildBlankInstanceStage(info, name, version, description, "",
                writeProps, agreeEula, m => Output.Log(m, 1, "Package"));

            if (!stage.Success)
            {
                Output.Log("制作失败: " + stage.Message, 3, "Package");
                return;
            }
            Emit(stage.StageDir, output, name);
        }

        private static string AskOptional(string title, string defaultValue)
        {
            var value = AnsiConsole.Ask(title + ":", defaultValue).Trim();
            return string.IsNullOrWhiteSpace(value) ? defaultValue : value;
        }

        private static string AskOutputPath(string fileStem)
        {
            var safe = string.Concat(fileStem.Split(Path.GetInvalidFileNameChars()));
            var defaultName = safe + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".zip";
            var defaultPath = Path.Combine(PackagesDir, defaultName);

            var output = AnsiConsole.Ask("输出文件([grey]zip, 回车使用默认路径[/]):", defaultPath).Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(output)) output = defaultPath;
            if (!output.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) output += ".zip";
            var full = Path.GetFullPath(output);

            if (File.Exists(full) && !AnsiConsole.Confirm($"文件已存在, 是否覆盖?\n{Markup.Escape(full)}", false))
                return AskOutputPath(fileStem);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            return full;
        }

        private static void Emit(string stageDir, string outputPath, string packageName)
        {
            var result = PackageBuilder.EmitStage(stageDir, outputPath, asZip: true, packageName,
                m => Output.Log(m, 1, "Package"));
            PackageArchive.TryDeleteDir(stageDir);
            if (result.Success)
                Output.Log($"完成: {result.OutputPath} ({result.FileCount} 个文件, {PackageBuilder.FormatSize(result.SizeBytes)})", 1, "Package");
            else
                Output.Log("输出失败: " + result.Message, 3, "Package");
        }

        /// <summary>列出 Content/Data/packages 下的包</summary>
        public static void ListPackages()
        {
            if (!Directory.Exists(PackagesDir))
            {
                Output.Log("还没有制作过包。", 1, "Package");
                return;
            }

            var files = Directory.EnumerateFiles(PackagesDir, "*.zip")
                .Concat(Directory.EnumerateDirectories(PackagesDir))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                Output.Log("还没有制作过包。", 1, "Package");
                return;
            }

            var table = new Table().Border(TableBorder.Rounded).Title("包列表");
            table.AddColumn("名称");
            table.AddColumn("类型");
            table.AddColumn("大小");
            table.AddColumn("修改时间");
            foreach (var path in files)
            {
                var isDir = Directory.Exists(path);
                var size = isDir ? PackageArchive.SizeOf(path) : new FileInfo(path).Length;
                var type = "-";
                try
                {
                    var manifest = PackageSpec.ReadManifest(path);
                    type = manifest.Type == PackageTypes.Project ? "全项目包" : "实例包";
                }
                catch { /* 不是有效包也照常列出 */ }

                table.AddRow(
                    Markup.Escape(Path.GetFileName(path)),
                    type,
                    PackageBuilder.FormatSize(size),
                    (isDir ? Directory.GetLastWriteTime(path) : File.GetLastWriteTime(path)).ToString("yyyy-MM-dd HH:mm"));
            }
            AnsiConsole.Write(table);
        }

        /// <summary>导入 packages 目录中的包(也可传任意路径)</summary>
        public static void ImportPackage(string nameOrPath)
        {
            var path = nameOrPath;
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                var candidate = Path.Combine(PackagesDir, nameOrPath);
                if (!candidate.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(candidate + ".zip"))
                    candidate += ".zip";
                path = candidate;
            }
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                Output.Log("找不到包: " + nameOrPath, 3, "Package");
                return;
            }

            Output.Log("正在导入包: " + path, 1, "Package");
            var (ok, msg) = PackageImporter.Import(path);
            Output.Log(msg, ok ? 1 : 3, "Package");
        }
    }
}
