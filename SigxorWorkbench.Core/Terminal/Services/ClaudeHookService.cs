using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SigxorWorkbench.Core.Terminal.Services;

/// <summary>
/// 生成 Claude Code hooks 配置与 PowerShell 脚本。
/// 通过全局用户设置（~/.claude/settings.json）注入 hooks，也会把 --settings 路径暴露给宿主作为兜底，
/// hook 读取 stdin 里的 Claude 事件（含 Claude 真实 session_id），把状态写入事件目录；宿主监听并转发给前端。
/// </summary>
public static class ClaudeHookSetup
{
    public const string SessionIdEnv = "SIGXORWORKBENCH_SESSION_ID";

    public static string HookDirectory => Path.Combine(AppPaths.UserDataDirectory, "claude-hooks");
    public static string ScriptPath => Path.Combine(HookDirectory, "hook.ps1");
    public static string SettingsPath => Path.Combine(HookDirectory, "settings.json");
    public static string EventsDirectory => Path.Combine(AppPaths.LocalDataDirectory, "claude-events");

    /// <summary>Claude Code 用户级设置文件路径（遵循 CLAUDE_CONFIG_DIR，默认 ~/.claude/settings.json）。</summary>
    public static string UserSettingsPath
    {
        get
        {
            string? configDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrWhiteSpace(configDir))
            {
                configDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".claude");
            }
            return Path.Combine(configDir, "settings.json");
        }
    }

    /// <summary>全局 hooks 是否已成功写入用户设置（成功时启动 claude 无需再传 --settings）。</summary>
    public static bool UserHooksInstalled { get; private set; }

    private static readonly (string Event, string State)[] HookEvents =
    {
        ("SessionStart", "session"),
        ("UserPromptSubmit", "running"),
        ("PermissionRequest", "permission"),
        ("Notification", "notification"),
        ("Stop", "done"),
        ("SessionEnd", "clear"),
    };

    // 纯 ASCII，避免 Windows PowerShell 5.1 的编码问题
    private const string HookScript = """
param(
    [Parameter(Mandatory = $true)][string]$State,
    [Parameter(Mandatory = $true)][string]$EventDir
)
$ErrorActionPreference = 'SilentlyContinue'
try {
    $reader = New-Object System.IO.StreamReader -ArgumentList ([Console]::OpenStandardInput()), ([System.Text.Encoding]::UTF8)
    $raw = $reader.ReadToEnd()
    $payload = $null
    if (-not [string]::IsNullOrWhiteSpace($raw)) {
        try { $payload = $raw | ConvertFrom-Json } catch { }
    }
    $sessionId = $env:SIGXORWORKBENCH_SESSION_ID
    if ([string]::IsNullOrWhiteSpace($sessionId)) { exit 0 }

    $notificationType = ''
    $message = ''
    $toolName = ''
    $claudeSessionId = ''
    if ($null -ne $payload) {
        $notificationType = [string]$payload.notification_type
        $message = [string]$payload.message
        $toolName = [string]$payload.tool_name
        $claudeSessionId = [string]$payload.session_id
    }

    $finalState = $State
    if ($State -eq 'permission') {
        $finalState = 'attention'
        $notificationType = 'permission_request'
        if ([string]::IsNullOrWhiteSpace($message)) {
            $message = $toolName
        }
    }
    elseif ($State -eq 'notification') {
        if ($notificationType -eq 'permission_prompt' -or $notificationType -eq 'elicitation_dialog') {
            $finalState = 'attention'
        }
        elseif ($notificationType -eq 'idle_prompt' -or $notificationType -eq 'auth_success') {
            exit 0
        }
        else {
            $finalState = 'attention'
        }
    }
    elseif ($State -eq 'session') {
        $finalState = 'session'
    }
    if ([string]::IsNullOrWhiteSpace($finalState)) { exit 0 }

    if (-not (Test-Path -LiteralPath $EventDir)) {
        New-Item -ItemType Directory -Path $EventDir -Force | Out-Null
    }
    $safe = ($sessionId -replace '[^A-Za-z0-9_-]', '_')
    $name = '{0}-{1}-{2}.json' -f $safe, $finalState, [DateTime]::UtcNow.Ticks
    $body = @{
        sessionId = $sessionId
        claudeSessionId = $claudeSessionId
        state = $finalState
        notificationType = $notificationType
        message = $message
        timestamp = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    } | ConvertTo-Json -Compress
    $tmp = Join-Path $EventDir ($name + '.tmp')
    $dest = Join-Path $EventDir $name
    $encoding = New-Object System.Text.UTF8Encoding -ArgumentList $false
    [System.IO.File]::WriteAllText($tmp, $body, $encoding)
    Move-Item -LiteralPath $tmp -Destination $dest -Force
} catch { }
exit 0
""";

    /// <summary>
    /// 写入（或更新）hook 脚本与 settings.json，并尝试把 hooks 合并进 Claude 用户设置，
    /// 返回 settings.json 路径。全局安装失败时宿主仍会通过 --settings 注入作为兜底。
    /// </summary>
    public static string EnsureInstalled()
    {
        Directory.CreateDirectory(HookDirectory);
        Directory.CreateDirectory(EventsDirectory);
        WriteIfChanged(ScriptPath, HookScript);
        WriteIfChanged(SettingsPath, BuildSettingsJson());
        // 自定义数据目录（测试 / 便携 / 多实例隔离）不改动用户全局设置，
        // 避免覆盖生产实例的 hooks；宿主会通过 --settings 注入本实例的 settings.json 作为兜底。
        UserHooksInstalled = !AppPaths.HasCustomUserDataDirectory && TryInstallUserHooks();
        return SettingsPath;
    }

    /// <summary>
    /// 把 SigxorWorkbench 的 hooks 合并进用户全局设置（~/.claude/settings.json）。
    /// 仅在默认数据目录下由 EnsureInstalled 自动调用；自定义数据目录或测试可直接调用。
    /// </summary>
    public static bool InstallUserHooks() => TryInstallUserHooks();

    private static string BuildSettingsJson()
    {
        var settings = new
        {
            hooks = HookEvents.ToDictionary(
                item => item.Event,
                item => new[] { HookEntry(item.State) }),
        };

        return JsonSerializer.Serialize(settings, new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
    }

    /// <summary>
    /// 把 SigxorWorkbench 的 hooks 合并进 ~/.claude/settings.json，让用户手动输入 claude 启动的会话
    /// 也能上报真实会话 id 与状态。保留用户已有的其它设置和 hooks；解析失败时不改动原文件。
    /// </summary>
    private static bool TryInstallUserHooks()
    {
        try
        {
            string path = UserSettingsPath;
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            JsonObject root;
            if (File.Exists(path))
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                if (string.IsNullOrWhiteSpace(raw))
                    root = new JsonObject();
                else if (JsonNode.Parse(raw) is JsonObject parsed)
                    root = parsed;
                else
                    return false;
            }
            else
            {
                root = new JsonObject();
            }

            if (root["hooks"] is not JsonObject hooks)
            {
                hooks = new JsonObject();
                root["hooks"] = hooks;
            }

            bool changed = false;
            foreach ((string eventName, string state) in HookEvents)
            {
                if (hooks[eventName] is not JsonArray entries)
                {
                    entries = new JsonArray();
                    hooks[eventName] = entries;
                    changed = true;
                }

                JsonObject desired = BuildHookEntryNode(state);
                int existingIndex = -1;
                int termWorkCount = 0;
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (!IsSigxorWorkbenchHookEntry(entries[i]))
                        continue;
                    termWorkCount++;
                    existingIndex = i;
                }

                if (termWorkCount == 1 && existingIndex >= 0 && JsonNode.DeepEquals(entries[existingIndex], desired))
                    continue;

                // 移除旧版本 / 旧数据目录 / 重复的 SigxorWorkbench hook，再写入当前版本
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (IsSigxorWorkbenchHookEntry(entries[i]))
                        entries.RemoveAt(i);
                }
                entries.Add(desired);
                changed = true;
            }

            if (!changed)
                return true;

            string json = root.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
            string tmp = path + ".sigxorworkbench.tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSigxorWorkbenchHookEntry(JsonNode? entry)
    {
        if (entry is not JsonObject obj || obj["hooks"] is not JsonArray hookArray)
            return false;
        foreach (JsonNode? hook in hookArray)
        {
            if (hook is not JsonObject hookObj || hookObj["args"] is not JsonArray args)
                continue;
            foreach (JsonNode? arg in args)
            {
                if (arg is not JsonValue value || !value.TryGetValue<string>(out string? text) || string.IsNullOrEmpty(text))
                    continue;
                if (string.Equals(text, ScriptPath, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (text.Contains("claude-hooks", StringComparison.OrdinalIgnoreCase)
                    && text.EndsWith("hook.ps1", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }
        return false;
    }

    private static JsonObject BuildHookEntryNode(string state) => new()
    {
        ["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = PowershellPath(),
            ["args"] = new JsonArray(
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                ScriptPath,
                "-State",
                state,
                "-EventDir",
                EventsDirectory),
            ["timeout"] = 30,
            ["async"] = true,
        }),
    };

    private static string PowershellPath()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        return File.Exists(path) ? path : "powershell.exe";
    }

    // 使用 exec 形式（command + args）避免经过 shell 解析引号；async 让 hook 后台执行不拖慢 Claude
    private static object HookEntry(string state) => new
    {
        hooks = new[]
        {
            new
            {
                type = "command",
                command = PowershellPath(),
                args = new[]
                {
                    "-NoProfile",
                    "-NonInteractive",
                    "-ExecutionPolicy",
                    "Bypass",
                    "-File",
                    ScriptPath,
                    "-State",
                    state,
                    "-EventDir",
                    EventsDirectory,
                },
                timeout = 30,
                @async = true,
            },
        },
    };

    private static void WriteIfChanged(string path, string content)
    {
        try
        {
            if (File.Exists(path) && string.Equals(File.ReadAllText(path, Encoding.UTF8), content, StringComparison.Ordinal))
                return;
        }
        catch
        {
            // 读取失败时直接重写
        }
        File.WriteAllText(path, content, new UTF8Encoding(false));
    }
}

public sealed record ClaudeStatusEvent(
    string SessionId,
    string State,
    string? Message,
    string? NotificationType,
    long Timestamp,
    string? ClaudeSessionId = null);

/// <summary>监听 hook 写入的事件文件，解析后抛给宿主。</summary>
public sealed class ClaudeEventWatcher : IDisposable
{
    private readonly string _directory;
    private readonly FileSystemWatcher _watcher;
    private bool _disposed;

    public event Action<ClaudeStatusEvent>? StatusChanged;

    public ClaudeEventWatcher(string? directory = null)
    {
        _directory = directory ?? ClaudeHookSetup.EventsDirectory;
        Directory.CreateDirectory(_directory);
        CleanupStaleFiles();

        _watcher = new FileSystemWatcher(_directory, "*.json")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            IncludeSubdirectories = false,
            EnableRaisingEvents = true,
        };
        _watcher.Created += OnFileChanged;
        _watcher.Changed += OnFileChanged;
        _watcher.Renamed += OnRenamed;
    }

    private void CleanupStaleFiles()
    {
        try
        {
            foreach (string pattern in new[] { "*.json", "*.tmp" })
            {
                foreach (string file in Directory.EnumerateFiles(_directory, pattern))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
            // ignore
        }
    }

    private void OnFileChanged(object sender, FileSystemEventArgs e) => TryProcess(e.FullPath);

    private void OnRenamed(object sender, RenamedEventArgs e) => TryProcess(e.FullPath);

    private void TryProcess(string path)
    {
        if (_disposed || !File.Exists(path))
            return;

        string? text = null;
        for (int attempt = 0; attempt < 3 && text is null; attempt++)
        {
            try
            {
                text = File.ReadAllText(path, Encoding.UTF8);
            }
            catch
            {
                Thread.Sleep(15);
            }
        }
        try { File.Delete(path); } catch { }
        if (string.IsNullOrWhiteSpace(text))
            return;

        try
        {
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;
            string? sessionId = GetString(root, "sessionId");
            string? state = GetString(root, "state");
            if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(state))
                return;
            string? claudeSessionId = GetString(root, "claudeSessionId");
            var status = new ClaudeStatusEvent(
                sessionId!,
                state!.ToLowerInvariant(),
                GetString(root, "message"),
                GetString(root, "notificationType"),
                GetLong(root, "timestamp"),
                string.IsNullOrWhiteSpace(claudeSessionId) ? null : claudeSessionId);
            StatusChanged?.Invoke(status);
        }
        catch
        {
            // 损坏的事件文件忽略
        }
    }

    private static string? GetString(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String)
            return value.GetString();
        return null;
    }

    private static long GetLong(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long number))
            return number;
        return 0;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Dispose();
        }
        catch
        {
            // ignore
        }
    }
}
