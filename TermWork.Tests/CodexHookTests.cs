using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TermWork.Core.Terminal.Services;

namespace TermWork.Tests;

[Collection("Environment")]
public class CodexHookTests
{
    [Fact]
    public async Task EnsureInstalled_WritesHooksJsonAndHookScriptReportsStatus()
    {
        using var tmp = new TempDir();
        using var codexCfg = new TempDir();
        string? previousDataDir = Environment.GetEnvironmentVariable("TERMWORK_DATA_DIR");
        string? previousCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("TERMWORK_DATA_DIR", tmp.Path);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexCfg.Path);
        try
        {
            string hooksPath = CodexHookSetup.EnsureInstalled();
            // 自定义数据目录不写用户全局 hooks.json，避免覆盖生产实例的配置
            Assert.False(CodexHookSetup.UserHooksInstalled);
            Assert.False(File.Exists(hooksPath));
            Assert.True(File.Exists(CodexHookSetup.ScriptPath));
            Assert.Equal(Path.Combine(codexCfg.Path, "hooks.json"), hooksPath);

            Assert.True(CodexHookSetup.InstallUserHooks());
            using (JsonDocument document = JsonDocument.Parse(File.ReadAllText(hooksPath)))
            {
                JsonElement hooks = document.RootElement.GetProperty("hooks");
                foreach (string eventName in new[] { "SessionStart", "UserPromptSubmit", "PermissionRequest", "Stop", "SessionEnd" })
                {
                    Assert.True(hooks.TryGetProperty(eventName, out JsonElement entries), $"缺少 hooks.{eventName}");
                    Assert.Equal(1, entries.GetArrayLength());
                }

                JsonElement permission = hooks.GetProperty("PermissionRequest")[0].GetProperty("hooks")[0];
                Assert.Equal("command", permission.GetProperty("type").GetString());
                string command = permission.GetProperty("command").GetString() ?? "";
                Assert.True(command.Contains(CodexHookSetup.ScriptPath), $"command={command} script={CodexHookSetup.ScriptPath}");
                Assert.Contains("-State permission", command);
                Assert.Contains("-EventDir", command);
                Assert.Equal(30, permission.GetProperty("timeout").GetInt32());
            }

            using var watcher = new CodexEventWatcher();
            var permissionReceived = new TaskCompletionSource<CodexStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StatusChanged += status =>
            {
                if (status.State == "attention")
                    permissionReceived.TrySetResult(status);
            };

            await RunHookAsync("permission", "test-session-1",
                """{"session_id":"01a28336-2a72-7a20-94dc-d01299def02b","hook_event_name":"PermissionRequest","tool_name":"Bash"}""");
            Task completed = await Task.WhenAny(permissionReceived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(completed == permissionReceived.Task, "Codex hook 未在 10 秒内上报事件");
            CodexStatusEvent status = await permissionReceived.Task;
            Assert.Equal("test-session-1", status.SessionId);
            Assert.Equal("01a28336-2a72-7a20-94dc-d01299def02b", status.CodexSessionId);
            Assert.Equal("attention", status.State);
            Assert.Equal("permission_request", status.NotificationType);
            Assert.Equal("Bash", status.Message);
            Assert.True(status.Timestamp > 0);

            var sessionReceived = new TaskCompletionSource<CodexStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StatusChanged += next =>
            {
                if (next.State == "session")
                    sessionReceived.TrySetResult(next);
            };
            await RunHookAsync("session", "test-session-1",
                """{"session_id":"01a28336-2a72-7a20-94dc-d01299def02b","hook_event_name":"SessionStart","source":"resume"}""");
            Task sessionCompleted = await Task.WhenAny(sessionReceived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(sessionCompleted == sessionReceived.Task, "Codex SessionStart hook 未在 10 秒内上报事件");
            CodexStatusEvent sessionStatus = await sessionReceived.Task;
            Assert.Equal("session", sessionStatus.State);
            Assert.Equal("01a28336-2a72-7a20-94dc-d01299def02b", sessionStatus.CodexSessionId);

            var doneReceived = new TaskCompletionSource<CodexStatusEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            watcher.StatusChanged += next =>
            {
                if (next.State == "done")
                    doneReceived.TrySetResult(next);
            };
            string longMessage = new('a', 220);
            await RunHookAsync("done", "test-session-1",
                $$"""{"session_id":"01a28336-2a72-7a20-94dc-d01299def02b","hook_event_name":"Stop","last_assistant_message":"完成\n\n{{longMessage}}"}""");
            Task doneCompleted = await Task.WhenAny(doneReceived.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.True(doneCompleted == doneReceived.Task, "Codex Stop hook 未在 10 秒内上报事件");
            CodexStatusEvent doneStatus = await doneReceived.Task;
            Assert.Equal("done", doneStatus.State);
            Assert.StartsWith("完成 ", doneStatus.Message);
            Assert.EndsWith("...", doneStatus.Message);
            Assert.True(doneStatus.Message!.Length <= 164);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERMWORK_DATA_DIR", previousDataDir);
            Environment.SetEnvironmentVariable("CODEX_HOME", previousCodexHome);
        }
    }

    [Fact]
    public void InstallUserHooks_MergesHooksIntoUserHooksJsonIdempotently()
    {
        using var tmp = new TempDir();
        using var codexCfg = new TempDir();
        string? previousDataDir = Environment.GetEnvironmentVariable("TERMWORK_DATA_DIR");
        string? previousCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("TERMWORK_DATA_DIR", tmp.Path);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexCfg.Path);
        try
        {
            string hooksPath = Path.Combine(codexCfg.Path, "hooks.json");
            File.WriteAllText(
                hooksPath,
                """{"custom":true,"hooks":{"Stop":[{"hooks":[{"type":"command","command":"echo user-stop"}]}],"UserPromptSubmit":[]}}""");

            CodexHookSetup.EnsureInstalled();
            Assert.True(CodexHookSetup.InstallUserHooks());
            Assert.True(CodexHookSetup.InstallUserHooks());

            Assert.True(File.Exists(hooksPath));
            using JsonDocument document = JsonDocument.Parse(File.ReadAllText(hooksPath));
            JsonElement root = document.RootElement;
            Assert.True(root.GetProperty("custom").GetBoolean());

            JsonElement hooks = root.GetProperty("hooks");
            foreach (string eventName in new[] { "SessionStart", "UserPromptSubmit", "PermissionRequest", "Stop", "SessionEnd" })
            {
                Assert.True(hooks.TryGetProperty(eventName, out JsonElement entries), $"缺少 hooks.{eventName}");
                Assert.Equal(eventName == "Stop" ? 2 : 1, entries.GetArrayLength());
            }

            JsonElement userEntry = hooks.GetProperty("Stop")[0];
            Assert.Equal("echo user-stop", userEntry.GetProperty("hooks")[0].GetProperty("command").GetString());
            JsonElement termWorkHook = hooks.GetProperty("Stop")[1].GetProperty("hooks")[0];
            Assert.Contains(CodexHookSetup.ScriptPath, termWorkHook.GetProperty("command").GetString() ?? "");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERMWORK_DATA_DIR", previousDataDir);
            Environment.SetEnvironmentVariable("CODEX_HOME", previousCodexHome);
        }
    }

    [Fact]
    public void InstallUserHooks_PreservesInvalidHooksJsonAndReportsFailure()
    {
        using var tmp = new TempDir();
        using var codexCfg = new TempDir();
        string? previousDataDir = Environment.GetEnvironmentVariable("TERMWORK_DATA_DIR");
        string? previousCodexHome = Environment.GetEnvironmentVariable("CODEX_HOME");
        Environment.SetEnvironmentVariable("TERMWORK_DATA_DIR", tmp.Path);
        Environment.SetEnvironmentVariable("CODEX_HOME", codexCfg.Path);
        try
        {
            string hooksPath = Path.Combine(codexCfg.Path, "hooks.json");
            const string invalid = "{ not valid json";
            File.WriteAllText(hooksPath, invalid);

            CodexHookSetup.EnsureInstalled();
            Assert.False(CodexHookSetup.UserHooksInstalled);
            Assert.False(CodexHookSetup.InstallUserHooks());
            Assert.Equal(invalid, File.ReadAllText(hooksPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("TERMWORK_DATA_DIR", previousDataDir);
            Environment.SetEnvironmentVariable("CODEX_HOME", previousCodexHome);
        }
    }

    private static async Task RunHookAsync(string state, string termworkSessionId, string stdinPayload)
    {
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
        startInfo.ArgumentList.Add(CodexHookSetup.ScriptPath);
        startInfo.ArgumentList.Add("-State");
        startInfo.ArgumentList.Add(state);
        startInfo.ArgumentList.Add("-EventDir");
        startInfo.ArgumentList.Add(CodexHookSetup.EventsDirectory);
        startInfo.Environment["TERMWORK_SESSION_ID"] = termworkSessionId;

        using Process process = Process.Start(startInfo)!;
        await process.StandardInput.WriteAsync(stdinPayload);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
    }
}
