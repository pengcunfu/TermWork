using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TermWork.Core.Terminal.Services;

/// <summary>
/// 生成 Codex CLI hooks 配置与 PowerShell 脚本。
/// 通过用户级 ~/.codex/hooks.json 注入 hooks（遵循 CODEX_HOME），hook 读取 stdin 里的 Codex 事件
/// （含真实 session_id）并写入事件目录；宿主监听并转发给前端。
/// Codex 对非托管 hooks 有信任校验，TermWork 启动 codex 时会追加 --dangerously-bypass-hook-trust。
/// </summary>
public static class CodexHookSetup
{
    public const string SessionIdEnv = ClaudeHookSetup.SessionIdEnv;

    public static string HookDirectory => Path.Combine(AppPaths.UserDataDirectory, "codex-hooks");
    public static string ScriptPath => Path.Combine(HookDirectory, "hook.ps1");
    public static string EventsDirectory => Path.Combine(AppPaths.LocalDataDirectory, "codex-events");

    /// <summary>Codex 用户级 hooks.json 路径（遵循 CODEX_HOME，默认 ~/.codex/hooks.json）。</summary>
    public static string UserHooksPath => Path.Combine(CodexHomeDirectory, "hooks.json");

    public static string CodexHomeDirectory
    {
        get
        {
            string? configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            if (!string.IsNullOrWhiteSpace(configured))
                return Path.GetFullPath(configured.Trim());
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".codex");
        }
    }

    /// <summary>全局 hooks 是否已成功写入用户 hooks.json（成功时启动 codex 才追加信任绕过参数）。</summary>
    public static bool UserHooksInstalled { get; private set; }

    private static readonly (string Event, string State)[] HookEvents =
    {
        ("SessionStart", "session"),
        ("UserPromptSubmit", "running"),
        ("PermissionRequest", "permission"),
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
    $sessionId = $env:TERMWORK_SESSION_ID
    if ([string]::IsNullOrWhiteSpace($sessionId)) { exit 0 }

    $codexSessionId = ''
    $message = ''
    $notificationType = ''
    if ($null -ne $payload) {
        $codexSessionId = [string]$payload.session_id
        if ($State -eq 'permission') {
            $notificationType = 'permission_request'
            $message = [string]$payload.tool_name
            if ([string]::IsNullOrWhiteSpace($message)) { $message = [string]$payload.reason }
            if ([string]::IsNullOrWhiteSpace($message)) { $message = [string]$payload.message }
            if ([string]::IsNullOrWhiteSpace($message)) { $message = [string]$payload.description }
        }
        elseif ($State -eq 'done') {
            $message = [string]$payload.last_assistant_message
        }
    }

    $finalState = ''
    if ($State -eq 'session') { $finalState = 'session' }
    elseif ($State -eq 'running') { $finalState = 'running' }
    elseif ($State -eq 'permission') { $finalState = 'attention' }
    elseif ($State -eq 'done') { $finalState = 'done' }
    elseif ($State -eq 'clear') { $finalState = 'clear' }
    else { exit 0 }

    if (-not [string]::IsNullOrWhiteSpace($message)) {
        $message = ($message -replace '\s+', ' ').Trim()
        if ($message.Length -gt 160) { $message = $message.Substring(0, 160) + '...' }
    }

    if (-not (Test-Path -LiteralPath $EventDir)) {
        New-Item -ItemType Directory -Path $EventDir -Force | Out-Null
    }
    $safe = ($sessionId -replace '[^A-Za-z0-9_-]', '_')
    $name = '{0}-{1}-{2}.json' -f $safe, $finalState, [DateTime]::UtcNow.Ticks
    $body = @{
        sessionId = $sessionId
        codexSessionId = $codexSessionId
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
Write-Output '{}'
exit 0
""";

    /// <summary>
    /// 写入（或更新）hook 脚本，并把 hooks 合并进 Codex 用户 hooks.json。
    /// 返回 hooks.json 路径；合并失败时 UserHooksInstalled 为 false。
    /// </summary>
    public static string EnsureInstalled()
    {
        Directory.CreateDirectory(HookDirectory);
        Directory.CreateDirectory(EventsDirectory);
        WriteIfChanged(ScriptPath, HookScript);
        // 自定义数据目录（测试 / 便携 / 多实例隔离）不改动用户全局 hooks.json，避免覆盖生产实例的配置。
        UserHooksInstalled = !AppPaths.HasCustomUserDataDirectory && TryInstallUserHooks();
        return UserHooksPath;
    }

    /// <summary>
    /// 把 TermWork 的 hooks 合并进用户全局 hooks.json（~/.codex/hooks.json）。
    /// 仅在默认数据目录下由 EnsureInstalled 自动调用；自定义数据目录或测试可直接调用。
    /// </summary>
    public static bool InstallUserHooks() => TryInstallUserHooks();

    private static bool TryInstallUserHooks()
    {
        try
        {
            string path = UserHooksPath;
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

            if (root["hooks"] is null)
                root["hooks"] = new JsonObject();
            if (root["hooks"] is not JsonObject hooks)
                return false;

            bool changed = false;
            foreach ((string eventName, string state) in HookEvents)
            {
                if (hooks[eventName] is null)
                    hooks[eventName] = new JsonArray();
                if (hooks[eventName] is not JsonArray entries)
                    return false;

                JsonObject desired = BuildHookGroup(state);
                int existingIndex = -1;
                int termWorkCount = 0;
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (!IsTermWorkHookGroup(entries[i]))
                        continue;
                    termWorkCount++;
                    existingIndex = i;
                }

                if (termWorkCount == 1 && existingIndex >= 0 && JsonNode.DeepEquals(entries[existingIndex], desired))
                    continue;

                // 移除旧版本 / 旧数据目录 / 重复的 TermWork hook，再写入当前版本
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (IsTermWorkHookGroup(entries[i]))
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
            string tmp = path + ".termwork.tmp";
            File.WriteAllText(tmp, json, new UTF8Encoding(false));
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsTermWorkHookGroup(JsonNode? entry)
    {
        if (entry is not JsonObject obj || obj["hooks"] is not JsonArray hooks)
            return false;
        foreach (JsonNode? handler in hooks)
        {
            if (handler is not JsonObject handlerObj)
                continue;
            if (handlerObj["command"] is not JsonValue value || !value.TryGetValue<string>(out string? command) || string.IsNullOrEmpty(command))
                continue;
            if (command.Contains(ScriptPath, StringComparison.OrdinalIgnoreCase))
                return true;
            if (command.Contains("codex-hooks", StringComparison.OrdinalIgnoreCase)
                && command.Contains("hook.ps1", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static JsonObject BuildHookGroup(string state) => new()
    {
        ["hooks"] = new JsonArray(new JsonObject
        {
            ["type"] = "command",
            ["command"] = BuildHookCommand(state),
            ["timeout"] = 30,
        }),
    };

    // Codex 在 Windows 上会按命令串直接拉起进程：可执行文件路径不能加引号（带引号会被当成文件名导致 hook 失败）
    private static string BuildHookCommand(string state) =>
        $"{PowershellPath()} -NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{ScriptPath}\" -State {state} -EventDir \"{EventsDirectory}\"";

    private static string PowershellPath()
    {
        string path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System),
            "WindowsPowerShell",
            "v1.0",
            "powershell.exe");
        if (File.Exists(path) && !path.Contains(' '))
            return path;
        return "powershell.exe";
    }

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

public sealed record CodexStatusEvent(
    string SessionId,
    string State,
    string? Message,
    string? NotificationType,
    long Timestamp,
    string? CodexSessionId = null);

/// <summary>监听 Codex hook 写入的事件文件，解析后抛给宿主。</summary>
public sealed class CodexEventWatcher : IDisposable
{
    private readonly string _directory;
    private readonly FileSystemWatcher _watcher;
    private bool _disposed;

    public event Action<CodexStatusEvent>? StatusChanged;

    public CodexEventWatcher(string? directory = null)
    {
        _directory = directory ?? CodexHookSetup.EventsDirectory;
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
            string? codexSessionId = GetString(root, "codexSessionId");
            var status = new CodexStatusEvent(
                sessionId!,
                state!.ToLowerInvariant(),
                GetString(root, "message"),
                GetString(root, "notificationType"),
                GetLong(root, "timestamp"),
                string.IsNullOrWhiteSpace(codexSessionId) ? null : codexSessionId);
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
