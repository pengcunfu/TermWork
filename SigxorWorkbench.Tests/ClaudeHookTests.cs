using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SigxorWorkbench.Core.Terminal.Services;

namespace SigxorWorkbench.Tests;

[Collection("Environment")]
public class ClaudeHookTests
{
    [Fact]
    public async Task EnsureInstalled_WritesSettingsAndHookScriptReportsStatus()
    {
        using var tmp = new TempDir();
        using var claudeCfg = new TempDir();
        string? previousDataDir = Environment.GetEnvironmentVariable("SIGXORWORKBENCH_DATA_DIR");
        string? previousConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SIGXORWORKBENCH_DATA_DIR", tmp.Path);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", claudeCfg.Path);
        try
        {
            string settingsPath = ClaudeHookSetup.EnsureInstalled();
            Assert.True(File.Exists(settingsPath));
            Assert.True(File.Exists(ClaudeHookSetup.ScriptPath));
            // 自定义数据目录不写用户全局设置，避免覆盖生产实例的 hooks
            Assert.False(ClaudeHookSetup.UserHooksInstalled);
            Assert.False(File.Exists(Path.Combine(claudeCfg.Path, "settings.json")));

            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(settingsPath)))
            {
                JsonElement hooks = document.RootElement.GetProperty("hooks");
                Assert.True(hooks.TryGetProperty("SessionStart", out _));
                Assert.True(hooks.TryGetProperty("UserPromptSubmit", out _));
                Assert.True(hooks.TryGetProperty("PermissionRequest", out _));
                Assert.True(hooks.TryGetProperty("Notification", out _));
                Assert.True(hooks.TryGetProperty("Stop", out _));
                Assert.True(hooks.TryGetProperty("SessionEnd", out _));

                JsonElement command = hooks.GetProperty("PermissionRequest")[0].GetProperty("hooks")[0];
                Assert.Equal("command", command.GetProperty("type").GetString());
                Assert.True(command.GetProperty("async").GetBoolean());
                Assert.Equal(ClaudeHookSetup.ScriptPath, command.GetProperty("args")[5].GetString());
                Assert.Equal("permission", command.GetProperty("args")[7].GetString());
            }

            using var watcher = new ClaudeEventWatcher();
            var received = new TaskCompletionSource<ClaudeStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StatusChanged += status => received.TrySetResult(status);

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(ClaudeHookSetup.ScriptPath);
            startInfo.ArgumentList.Add("-State");
            startInfo.ArgumentList.Add("notification");
            startInfo.ArgumentList.Add("-EventDir");
            startInfo.ArgumentList.Add(ClaudeHookSetup.EventsDirectory);
            startInfo.Environment["SIGXORWORKBENCH_SESSION_ID"] = "test-session-1";

            using Process process = Process.Start(startInfo)!;
            await process.StandardInput.WriteAsync(
                """{"session_id":"claude-real-id","notification_type":"permission_prompt","message":"Claude needs your permission to use Bash"}""");
            process.StandardInput.Close();
            await process.WaitForExitAsync();

            Task completed = await Task.WhenAny(received.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(completed == received.Task, "hook 未在 10 秒内上报事件");
            ClaudeStatusEvent status = await received.Task;
            Assert.Equal("test-session-1", status.SessionId);
            Assert.Equal("claude-real-id", status.ClaudeSessionId);
            Assert.Equal("attention", status.State);
            Assert.Equal("permission_prompt", status.NotificationType);
            Assert.Contains("permission", status.Message);
            Assert.True(status.Timestamp > 0);

            // SessionStart 事件：仅上报真实会话 id 与 session 状态
            var sessionReceived = new TaskCompletionSource<ClaudeStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StatusChanged += next =>
            {
                if (next.State == "session")
                    sessionReceived.TrySetResult(next);
            };
            startInfo.ArgumentList[7] = "session";
            using Process sessionProcess = Process.Start(startInfo)!;
            await sessionProcess.StandardInput.WriteAsync("""{"session_id":"claude-real-id","hook_event_name":"SessionStart"}""");
            sessionProcess.StandardInput.Close();
            await sessionProcess.WaitForExitAsync();

            Task sessionCompleted = await Task.WhenAny(sessionReceived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(sessionCompleted == sessionReceived.Task, "SessionStart hook 未在 10 秒内上报事件");
            ClaudeStatusEvent sessionStatus = await sessionReceived.Task;
            Assert.Equal("session", sessionStatus.State);
            Assert.Equal("claude-real-id", sessionStatus.ClaudeSessionId);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIGXORWORKBENCH_DATA_DIR", previousDataDir);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfigDir);
        }
    }

    [Fact]
    public void InstallUserHooks_MergesHooksIntoUserSettingsIdempotently()
    {
        using var tmp = new TempDir();
        using var claudeCfg = new TempDir();
        string? previousDataDir = Environment.GetEnvironmentVariable("SIGXORWORKBENCH_DATA_DIR");
        string? previousConfigDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        Environment.SetEnvironmentVariable("SIGXORWORKBENCH_DATA_DIR", tmp.Path);
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", claudeCfg.Path);
        try
        {
            string userSettings = Path.Combine(claudeCfg.Path, "settings.json");
            File.WriteAllText(
                userSettings,
                """{"theme":"dark","hooks":{"UserPromptSubmit":[{"hooks":[{"type":"command","command":"echo user-hook"}]}]}}""");

            ClaudeHookSetup.EnsureInstalled();
            Assert.True(ClaudeHookSetup.InstallUserHooks());
            Assert.True(ClaudeHookSetup.InstallUserHooks());
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(userSettings));
            JsonElement root = document.RootElement;
            Assert.Equal("dark", root.GetProperty("theme").GetString());

            JsonElement hooks = root.GetProperty("hooks");
            foreach (string eventName in new[]
            {
                "SessionStart",
                "UserPromptSubmit",
                "PermissionRequest",
                "Notification",
                "Stop",
                "SessionEnd",
            })
            {
                Assert.True(hooks.TryGetProperty(eventName, out JsonElement entries), $"缺少 hooks.{eventName}");
                Assert.Equal(eventName == "UserPromptSubmit" ? 2 : 1, entries.GetArrayLength());
            }

            JsonElement userEntry = hooks.GetProperty("UserPromptSubmit")[0];
            Assert.Equal("echo user-hook", userEntry.GetProperty("hooks")[0].GetProperty("command").GetString());
            JsonElement termWorkHook = hooks.GetProperty("UserPromptSubmit")[1].GetProperty("hooks")[0];
            Assert.Equal(ClaudeHookSetup.ScriptPath, termWorkHook.GetProperty("args")[5].GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SIGXORWORKBENCH_DATA_DIR", previousDataDir);
            Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", previousConfigDir);
        }
    }
}
