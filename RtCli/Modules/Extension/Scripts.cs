using CSScriptLib;
using RtCli.Modules;
using RtCli.Modules.Extension;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Spectre.Console;

namespace RtCli.Modules.Extension
{
    /// <summary>
    /// 脚本配置项
    /// </summary>
    public class ScriptItem
    {
        /// <summary>
        /// 脚本文件路径（相对于Scripts目录）
        /// </summary>
        public string File { get; set; } = "";

        /// <summary>
        /// 触发加载/执行的事件名称
        /// 仅支持内置事件类名(如ServerStartEvent)、CustomPlayerEvent(通配全部自定义玩家事件)
        /// 或player_event.customs中定义的自定义事件键；其他值无效并告警，脚本不会订阅
        /// </summary>
        public string TriggerEvent { get; set; } = "";

        /// <summary>
        /// 是否启用
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// 传入脚本的参数
        /// </summary>
        public string Input { get; set; } = "";
    }

    /// <summary>
    /// 脚本配置
    /// </summary>
    public class ScriptsSettings
    {
        /// <summary>
        /// 脚本项字典，键为脚本名称
        /// </summary>
        public Dictionary<string, ScriptItem> Scripts { get; set; } = new();
    }

    /// <summary>
    /// 脚本引擎，支持C#(.cs)和Python(.py)脚本的加载与事件触发执行
    /// </summary>
    internal class Scripts
    {
        private const string ThisName = "Scripts";
        private static readonly string ScriptsDirectory = Path.Combine("Content", "Scripts");
        private static readonly string AbsoluteScriptsPath = Path.GetFullPath(ScriptsDirectory);

        /// <summary>Python脚本执行超时(毫秒), 超时强制终止, 避免卡死事件线程</summary>
        private const int PythonTimeoutMs = 120_000;

        /// <summary>脚本单次输出最大字符数</summary>
        private const int PythonMaxOutputChars = 4000;
        private static ScriptsSettings _settings = new();
        private static readonly Dictionary<string, dynamic> _loadedCsScripts = new();
        private static readonly object _loadedCsScriptsLock = new object();
        private static bool _isInitialized = false;

        /// <summary>事件触发脚本的全局并发上限(超出则排队, 避免事件风暴拉起大量脚本进程)</summary>
        private const int MaxConcurrentScriptRuns = 4;
        private static readonly SemaphoreSlim _scriptRunLimit = new(MaxConcurrentScriptRuns, MaxConcurrentScriptRuns);
        /// <summary>同一脚本的执行串行化(保持事件顺序, 避免同一脚本并发修改状态)</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _perScriptRunLimit = new();

        private static void Log(string msg, int msgType, string name)
        {
            Output.Log(Markup.Escape(msg), msgType, name);
        }

        /// <summary>
        /// 获取当前脚本配置
        /// </summary>
        public static ScriptsSettings GetSettings() => _settings;

        /// <summary>
        /// 获取脚本目录绝对路径
        /// </summary>
        public static string GetScriptsDirectory() => AbsoluteScriptsPath;

        /// <summary>
        /// 初始化脚本系统，加载配置并注册事件订阅
        /// </summary>
        public static void Initialize()
        {
            if (_isInitialized) return;

            if (!Directory.Exists(AbsoluteScriptsPath))
            {
                Directory.CreateDirectory(AbsoluteScriptsPath);
                Log($"创建脚本目录: {AbsoluteScriptsPath}", 1, ThisName);
            }

            // 生成示例脚本文件
            string exampleCsPath = Path.Combine(AbsoluteScriptsPath, "example.cs");
            if (!File.Exists(exampleCsPath))
            {
                File.WriteAllText(exampleCsPath, @"using System;
using System.Text.Json;

public class Script
{
    public void Execute(string input = """", string eventName = """")
    {
        Console.WriteLine($""[Example CS] event={eventName}"");

        // 玩家事件触发时, input为JSON格式的事件参数
        if (!string.IsNullOrEmpty(input) && input.StartsWith(""{""))
        {
            try
            {
                using var doc = JsonDocument.Parse(input);
                if (doc.RootElement.TryGetProperty(""player_name"", out var nameEl))
                    Console.WriteLine($""  玩家: {nameEl.GetString()}"");
                if (doc.RootElement.TryGetProperty(""player_trigger_time"", out var timeEl))
                    Console.WriteLine($""  时间: {timeEl.GetString()}"");
            }
            catch { }
        }
        else if (!string.IsNullOrEmpty(input))
        {
            Console.WriteLine($""  input={input}"");
        }
    }
}
");
                Log($"创建示例C#脚本: {exampleCsPath}", 1, ThisName);
            }

            string examplePyPath = Path.Combine(AbsoluteScriptsPath, "example.py");
            if (!File.Exists(examplePyPath))
            {
                File.WriteAllText(examplePyPath, @"import sys

def main():
    input_arg = """"
    event_name = """"

    # Parse arguments
    args = sys.argv[1:]
    i = 0
    while i < len(args):
        if args[i] == ""--event"" and i + 1 < len(args):
            event_name = args[i + 1]
            i += 2
        else:
            input_arg = args[i]
            i += 1

    print(f""[Example Py] input={input_arg}, event={event_name}"")

if __name__ == ""__main__"":
    main()
");
                Log($"创建示例Python脚本: {examplePyPath}", 1, ThisName);
            }

            _isInitialized = true;
        }

        /// <summary>
        /// 加载脚本配置并注册事件触发器
        /// </summary>
        public static void LoadSettingsAndSubscribe()
        {
            _settings = RtCli.Modules.Unit.ContentManager.LoadScriptsSettings();

            if (_settings.Scripts.Count == 0)
            {
                Log("没有已配置的脚本", 1, ThisName);
                return;
            }

            int subscribedCount = 0;
            foreach (var kvp in _settings.Scripts)
            {
                string scriptName = kvp.Key;
                ScriptItem item = kvp.Value;

                if (!item.Enabled)
                {
                    Log($"已禁用脚本: {scriptName}", 1, ThisName);
                    continue;
                }

                if (string.IsNullOrEmpty(item.File))
                {
                    Log($"无法加载脚本 {scriptName} 其未指定文件路径", 2, ThisName);
                    continue;
                }

                string extension = Path.GetExtension(item.File).ToLower();
                if (extension != ".cs" && extension != ".py")
                {
                    Log($"脚本 {scriptName} 不支持的文件类型: {extension}（仅支持 .cs 和 .py）", 2, ThisName);
                    continue;
                }

                if (string.IsNullOrEmpty(item.TriggerEvent))
                {
                    Log($"脚本 {scriptName} 未指定触发事件，将在启动时加载", 1, ThisName);
                    ExecuteScript(scriptName, item);
                    subscribedCount++;
                    continue;
                }

                SubscribeToEvent(scriptName, item);
                subscribedCount++;
            }

            Log($"脚本加载完成，已注册 {subscribedCount} 个脚本", 1, ThisName);
        }

        /// <summary>
        /// 根据事件名称订阅脚本执行
        /// </summary>
        private static void SubscribeToEvent(string scriptName, ScriptItem item)
        {
            // 先校验事件名有效性，避免不存在的事件名被静默当作自定义事件订阅
            if (!EventNames.IsValidEventName(item.TriggerEvent))
            {
                Log($"脚本 {scriptName} 的事件名无效: {item.TriggerEvent}；合法事件: {EventNames.GetValidEventsDescription()}", 3, ThisName);
                return;
            }

            // 事件处理器不得在发布线程同步执行: 单个脚本(尤其 Python 最长 120 秒)会阻塞事件发布方
            // (例如退出流程、日志读取线程), 因此改为后台排队执行
            Action<RtEvent> handler = e => QueueScriptExecution(scriptName, item, e);

            switch (item.TriggerEvent)
            {
                case "ModeSelectedEvent":
                    EventBus.Subscribe<ModeSelectedEvent>(e => handler(e), ThisName);
                    break;
                case "ProgramStartupEvent":
                    EventBus.Subscribe<ProgramStartupEvent>(e => handler(e), ThisName);
                    break;
                case "ProgramShutdownEvent":
                    EventBus.Subscribe<ProgramShutdownEvent>(e => handler(e), ThisName);
                    break;
                case "ExtensionLoadEvent":
                    EventBus.Subscribe<ExtensionLoadEvent>(e => handler(e), ThisName);
                    break;
                case "ExtensionUnloadEvent":
                    EventBus.Subscribe<ExtensionUnloadEvent>(e => handler(e), ThisName);
                    break;
                case "ServerStartEvent":
                    EventBus.Subscribe<ServerStartEvent>(e => handler(e), ThisName);
                    break;
                case "ServerStopEvent":
                    EventBus.Subscribe<ServerStopEvent>(e => handler(e), ThisName);
                    break;
                case "ServerDoneEvent":
                    EventBus.Subscribe<ServerDoneEvent>(e => handler(e), ThisName);
                    break;
                case "ServerCrashEvent":
                    EventBus.Subscribe<ServerCrashEvent>(e => handler(e), ThisName);
                    break;
                case "ServerStopUnresponsiveEvent":
                    EventBus.Subscribe<ServerStopUnresponsiveEvent>(e => handler(e), ThisName);
                    break;
                case "AutoRestartEvent":
                    EventBus.Subscribe<AutoRestartEvent>(e => handler(e), ThisName);
                    break;
                case "BackupStartEvent":
                    EventBus.Subscribe<BackupStartEvent>(e => handler(e), ThisName);
                    break;
                case "BackupCompleteEvent":
                    EventBus.Subscribe<BackupCompleteEvent>(e => handler(e), ThisName);
                    break;
                case "TaskExecuteEvent":
                    EventBus.Subscribe<TaskExecuteEvent>(e => handler(e), ThisName);
                    break;
                case "SchedulerStartEvent":
                    EventBus.Subscribe<SchedulerStartEvent>(e => handler(e), ThisName);
                    break;
                case "SchedulerStopEvent":
                    EventBus.Subscribe<SchedulerStopEvent>(e => handler(e), ThisName);
                    break;
                case "CommandExecuteEvent":
                    EventBus.Subscribe<CommandExecuteEvent>(e => handler(e), ThisName);
                    break;
                case "ConfigReloadEvent":
                    EventBus.Subscribe<ConfigReloadEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerJoinEvent":
                    EventBus.Subscribe<PlayerJoinEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerConnectEvent":
                    EventBus.Subscribe<PlayerConnectEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerLostEvent":
                    EventBus.Subscribe<PlayerLostEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerLeaveEvent":
                    EventBus.Subscribe<PlayerLeaveEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerCommandEvent":
                    EventBus.Subscribe<PlayerCommandEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerChatEvent":
                    EventBus.Subscribe<PlayerChatEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerSetModeEvent":
                    EventBus.Subscribe<PlayerSetModeEvent>(e => handler(e), ThisName);
                    break;
                case "LuckPermsChangeEvent":
                    EventBus.Subscribe<LuckPermsChangeEvent>(e => handler(e), ThisName);
                    break;
                case "PacketInitializeEvent":
                    EventBus.Subscribe<PacketInitializeEvent>(e => handler(e), ThisName);
                    break;
                case "PacketStopEvent":
                    EventBus.Subscribe<PacketStopEvent>(e => handler(e), ThisName);
                    break;
                case "PacketClientEvent":
                    EventBus.Subscribe<PacketClientEvent>(e => handler(e), ThisName);
                    break;
                case "PacketServerEvent":
                    EventBus.Subscribe<PacketServerEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerOpEvent":
                    EventBus.Subscribe<PlayerOpEvent>(e => handler(e), ThisName);
                    break;
                case "PlayerBanEvent":
                    EventBus.Subscribe<PlayerBanEvent>(e => handler(e), ThisName);
                    break;
                case "ServerStatusEvent":
                    EventBus.Subscribe<ServerStatusEvent>(e => handler(e), ThisName);
                    break;
                case "CustomPlayerEvent":
                    // 字面量CustomPlayerEvent为通配名: 订阅全部自定义玩家事件
                    EventBus.Subscribe<CustomPlayerEvent>(e => handler(e), ThisName);
                    break;
                default:
                    // 其余合法事件名为player_event.customs中定义的自定义事件键: 按事件名过滤后触发
                    EventBus.Subscribe<CustomPlayerEvent>(e =>
                    {
                        if (!string.Equals(e.EventName, item.TriggerEvent, StringComparison.OrdinalIgnoreCase))
                            return;
                        handler(e);
                    }, ThisName);
                    break;
            }

            Log($"脚本 {scriptName} 已订阅事件: {item.TriggerEvent}", 1, ThisName);
        }

        /// <summary>
        /// 执行脚本（无事件触发）
        /// </summary>
        public static void ExecuteScript(string scriptName, ScriptItem item)
        {
            ExecuteScript(scriptName, item, null, CancellationToken.None);
        }

        public static bool ExecuteScriptByName(string scriptName, CancellationToken ct = default)
        {
            if (_settings.Scripts.TryGetValue(scriptName, out var item))
            {
                if (!item.Enabled)
                {
                    Log($"脚本 {scriptName} 已禁用", 2, ThisName);
                    return false;
                }

                ExecuteScript(scriptName, item, null, ct);
                return true;
            }
            else
            {
                Log($"未找到脚本: {scriptName}", 2, ThisName);
                return false;
            }
        }

        /// <summary>
        /// 执行脚本(可传入取消令牌; Python 脚本取消时强制终止子进程, C# 脚本无法中断但会拒绝启动)
        /// </summary>
        public static void ExecuteScript(string scriptName, ScriptItem item, RtEvent? eventArgs, CancellationToken ct = default)
        {
            if (ct.IsCancellationRequested)
            {
                Log($"脚本 {scriptName} 已取消执行", 2, ThisName);
                return;
            }

            string filePath = ResolveScriptPath(item.File);
            if (string.IsNullOrEmpty(filePath))
                return;
            if (!File.Exists(filePath))
            {
                Log($"脚本文件不存在: {filePath}", 2, ThisName);
                return;
            }

            string extension = Path.GetExtension(filePath).ToLower();

            try
            {
                switch (extension)
                {
                    case ".cs":
                        ExecuteCsScript(scriptName, filePath, item, eventArgs, ct);
                        break;
                    case ".py":
                        ExecutePyScript(scriptName, filePath, item, eventArgs, ct);
                        break;
                }
            }
            catch (Exception ex)
            {
                var inner = ex;
                while (inner is System.Reflection.TargetInvocationException && inner.InnerException != null)
                    inner = inner.InnerException;
                Log($"脚本执行失败 {scriptName}: {inner.GetType().Name}: {inner.Message}", 3, ThisName);
                Output.Debug(ex, $"脚本执行异常堆栈: {scriptName}", ThisName);
            }
        }

        /// <summary>
        /// 解析脚本文件路径(只允许 Scripts 目录内的文件, 拒绝绝对路径越界/../ 穿越)
        /// </summary>
        private static string ResolveScriptPath(string file)
        {
            if (string.IsNullOrWhiteSpace(file))
                return "";

            string full = Path.GetFullPath(Path.IsPathRooted(file)
                ? file
                : Path.Combine(AbsoluteScriptsPath, file));

            string root = AbsoluteScriptsPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                          + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                Log($"脚本路径越界(仅允许 {AbsoluteScriptsPath} 内的文件): {file}", 3, ThisName);
                return "";
            }

            return full;
        }

        /// <summary>
        /// 把事件触发的脚本执行投递到后台线程(不阻塞事件发布线程)。
        /// 同一脚本串行执行, 全局限制并发数。
        /// </summary>
        private static void QueueScriptExecution(string scriptName, ScriptItem item, RtEvent e)
        {
            _ = Task.Run(async () =>
            {
                var perScript = _perScriptRunLimit.GetOrAdd(scriptName, _ => new SemaphoreSlim(1, 1));
                await perScript.WaitAsync().ConfigureAwait(false);
                try
                {
                    await _scriptRunLimit.WaitAsync().ConfigureAwait(false);
                    try { ExecuteScript(scriptName, item, e); }
                    finally { _scriptRunLimit.Release(); }
                }
                catch (Exception ex)
                {
                    Log($"脚本 {scriptName} 后台执行失败: {ex.Message}", 3, ThisName);
                }
                finally
                {
                    perScript.Release();
                }
            });
        }

        /// <summary>
        /// 执行C#脚本（使用CS-Script）
        /// </summary>
        private static void ExecuteCsScript(string scriptName, string filePath, ScriptItem item, RtEvent? eventArgs, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                Log($"C#脚本 {scriptName} 已取消执行", 2, ThisName);
                return;
            }

            dynamic script;
            lock (_loadedCsScriptsLock)
            {
                if (!_loadedCsScripts.TryGetValue(scriptName, out script))
                {
                    script = CSScript.Evaluator
                        .ReferenceAssembly(Assembly.GetExecutingAssembly())
                        .ReferenceDomainAssemblies()
                        .LoadFile(filePath);

                    _loadedCsScripts[scriptName] = script;
                    Log($"C#脚本已加载: {scriptName}", 1, ThisName);
                }
            }

            try
            {
                string inputArg = item.Input ?? "";
                string eventArg = eventArgs?.EventName ?? "";

                // 玩家事件触发时，将事件参数序列化为JSON作为input传入
                if (eventArgs != null && IsPlayerEvent(eventArgs))
                {
                    inputArg = SerializePlayerEvent(eventArgs);
                }

                var type = ((object)script).GetType();
                var method = type.GetMethod("Execute", new[] { typeof(string), typeof(string) });
                object?[]? invokeArgs;
                if (method != null)
                {
                    invokeArgs = new object[] { inputArg, eventArg };
                }
                else
                {
                    method = type.GetMethod("Execute", new[] { typeof(string) });
                    if (method != null)
                    {
                        invokeArgs = new object[] { inputArg };
                    }
                    else
                    {
                        method = type.GetMethod("Execute", Type.EmptyTypes);
                        if (method != null)
                        {
                            invokeArgs = null;
                        }
                        else
                        {
                            Log($"C#脚本 {scriptName} 未找到 Execute 方法", 3, ThisName);
                            return;
                        }
                    }
                }

                // C# 脚本无法从外部中断: 放到独立线程执行并按令牌等待,
                // 取消/超时后放弃等待, 不再阻塞调用方(调度器 worker / 事件线程)
                var invokeTask = Task.Run(() => method.Invoke(script, invokeArgs));
                try
                {
                    invokeTask.WaitAsync(ct).GetAwaiter().GetResult();
                }
                catch (OperationCanceledException)
                {
                    Log($"C#脚本 {scriptName} 已取消或超时, 放弃等待(脚本线程仍在后台运行)", 2, ThisName);
                }
            }
            catch (Exception ex)
            {
                Log($"C#脚本执行异常 {scriptName}: {ex.Message}", 3, ThisName);
            }
        }

        /// <summary>
        /// 执行Python脚本（使用Python解释器）
        /// </summary>
        private static void ExecutePyScript(string scriptName, string filePath, ScriptItem item, RtEvent? eventArgs, CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
            {
                Log($"Python脚本 {scriptName} 已取消执行", 2, ThisName);
                return;
            }

            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "python" : "python3",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
                CreateNoWindow = true
            };
            psi.Environment["PYTHONUTF8"] = "1";

            // 用 ArgumentList 传参: 不再拼接命令行字符串, 空格/引号/中文由运行时转义, 不会截断或注入
            psi.ArgumentList.Add("-X");
            psi.ArgumentList.Add("utf8");
            psi.ArgumentList.Add(filePath);

            string input = item.Input ?? "";
            if (eventArgs != null && IsPlayerEvent(eventArgs))
                input = SerializePlayerEvent(eventArgs);
            if (!string.IsNullOrEmpty(input))
                psi.ArgumentList.Add(input);
            if (eventArgs != null)
            {
                psi.ArgumentList.Add("--event");
                psi.ArgumentList.Add(eventArgs.EventName);
            }

            using var process = Process.Start(psi);
            if (process == null)
            {
                Log($"无法启动Python进程: {scriptName}", 3, ThisName);
                return;
            }

            // 取消(超时/调度器停止)时强制终止子进程, 避免长脚本继续占用资源
            using var cancelRegistration = ct.Register(() =>
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            });

            // stdout/stderr 必须异步并行读取: 同步 ReadToEnd 在子进程写满管道缓冲区时会互相等待导致永久死锁
            Task<string> outTask = process.StandardOutput.ReadToEndAsync();
            Task<string> errTask = process.StandardError.ReadToEndAsync();

            bool exited = process.WaitForExit(PythonTimeoutMs);
            if (!exited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                try { process.WaitForExit(5000); } catch { }
                Log($"Python脚本执行超时({PythonTimeoutMs / 1000}秒) {scriptName}, 已强制终止", 3, ThisName);
            }

            string output = TruncateScriptOutput(outTask.GetAwaiter().GetResult());
            string error = TruncateScriptOutput(errTask.GetAwaiter().GetResult());

            if (!string.IsNullOrEmpty(output))
                Log($"[Python:{scriptName}] {output}", 1, ThisName);

            if (!exited)
            {
                if (!string.IsNullOrEmpty(error))
                    Log($"Python脚本超时输出 {scriptName}: {error}", 3, ThisName);
            }
            else if (process.ExitCode != 0 && !string.IsNullOrEmpty(error))
            {
                Log($"Python脚本执行错误 {scriptName}: {error}", 3, ThisName);
            }
        }

        /// <summary>限制脚本输出长度, 避免刷屏与内存占用(保留尾部截断提示)</summary>
        private static string TruncateScriptOutput(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            string trimmed = text.Trim();
            if (trimmed.Length <= PythonMaxOutputChars) return trimmed;
            return trimmed.Substring(0, PythonMaxOutputChars)
                 + $"\n...(输出过长已截断, 原始 {trimmed.Length} 字符)";
        }

        /// <summary>
        /// 判断是否为玩家事件
        /// </summary>
        private static bool IsPlayerEvent(RtEvent e)
        {
            return e is PlayerJoinEvent or PlayerConnectEvent or PlayerLostEvent
                or PlayerLeaveEvent or PlayerCommandEvent or PlayerChatEvent
                or PlayerSetModeEvent or CustomPlayerEvent
                or LuckPermsChangeEvent;
        }

        /// <summary>
        /// 将玩家事件参数序列化为JSON
        /// </summary>
        private static string SerializePlayerEvent(RtEvent e)
        {
            var dict = new Dictionary<string, string>();
            dict["event_name"] = e.EventName;

            switch (e)
            {
                case PlayerJoinEvent je:
                    dict["player_name"] = je.PlayerName;
                    dict["player_trigger_time"] = je.PlayerTriggerTime;
                    break;
                case PlayerConnectEvent ce:
                    dict["player_name"] = ce.PlayerName;
                    dict["player_trigger_time"] = ce.PlayerTriggerTime;
                    dict["player_ip"] = ce.PlayerIp;
                    break;
                case PlayerLostEvent le:
                    dict["player_name"] = le.PlayerName;
                    dict["player_trigger_time"] = le.PlayerTriggerTime;
                    dict["player_lost_reason"] = le.PlayerLostReason;
                    break;
                case PlayerLeaveEvent lve:
                    dict["player_name"] = lve.PlayerName;
                    dict["player_trigger_time"] = lve.PlayerTriggerTime;
                    break;
                case PlayerCommandEvent cme:
                    dict["player_name"] = cme.PlayerName;
                    dict["player_trigger_time"] = cme.PlayerTriggerTime;
                    dict["command"] = cme.Command;
                    break;
                case PlayerChatEvent che:
                    dict["player_name"] = che.PlayerName;
                    dict["player_trigger_time"] = che.PlayerTriggerTime;
                    dict["message"] = che.Message;
                    break;
                case PlayerSetModeEvent sme:
                    dict["player_name"] = sme.PlayerName;
                    dict["player_trigger_time"] = sme.PlayerTriggerTime;
                    dict["player_mode"] = sme.PlayerMode;
                    break;
                case CustomPlayerEvent cpe:
                    dict["player_name"] = cpe.PlayerName;
                    dict["player_trigger_time"] = cpe.PlayerTriggerTime;
                    foreach (var kvp in cpe.Parameters)
                        dict[kvp.Key] = kvp.Value;
                    break;
                case LuckPermsChangeEvent lpe:
                    dict["actor_uuid"] = lpe.ActorUuid;
                    dict["actor_name"] = lpe.ActorName;
                    dict["type"] = lpe.Type;
                    dict["acted_uuid"] = lpe.ActedUuid;
                    dict["acted_name"] = lpe.ActedName;
                    dict["action"] = lpe.Action;
                    break;
            }

            return System.Text.Json.JsonSerializer.Serialize(dict);
        }

        /// <summary>
        /// 卸载所有已加载的C#脚本
        /// </summary>
        public static void UnloadAll()
        {
            lock (_loadedCsScriptsLock) { _loadedCsScripts.Clear(); }
            EventBus.UnsubscribeAll(ThisName);
            Log("所有脚本已卸载", 1, ThisName);
        }

        /// <summary>
        /// 重新加载脚本配置
        /// </summary>
        public static void Reload()
        {
            UnloadAll();
            LoadSettingsAndSubscribe();
        }
    }
}
