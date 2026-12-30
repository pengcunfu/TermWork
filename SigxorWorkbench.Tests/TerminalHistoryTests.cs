using System.Text;
using SigxorWorkbench.Core.Terminal.Services;

namespace SigxorWorkbench.Tests;

public class TerminalHistoryTests
{
    private static async Task<bool> WaitForAsync(Func<string> read, Func<string, bool> predicate, int timeoutMs = 10000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (predicate(read()))
                return true;
            await Task.Delay(100);
        }
        return predicate(read());
    }

    [Fact]
    public async Task PowerShell_TerminalsHaveIndependentHistoryAndArrowUpRecallsPrevious()
    {
        var shells = ShellCatalog.GetShells();
        var psShell = shells.FirstOrDefault(s => s.Id is "pwsh" or "powershell" && s.Available);
        if (psShell is null)
            return;

        using var work = new TempDir();
        using var historyRoot = new TempDir();
        using var manager = new TerminalManager(historyRoot.Path);
        var output = new StringBuilder();
        manager.DataReceived += (_, data) =>
        {
            lock (output)
                output.Append(Encoding.UTF8.GetString(data));
        };
        string ReadOutput()
        {
            lock (output)
                return output.ToString();
        }

        // 预置第一个终端的历史文件：上箭头应当能取回其中的命令
        string alphaDir = Path.Combine(historyRoot.Path, "alpha");
        Directory.CreateDirectory(alphaDir);
        string alphaFile = Path.Combine(alphaDir, "powershell_history.txt");
        File.WriteAllText(alphaFile, "echo alpha-history-line\r\n", new UTF8Encoding(false));

        var alpha = manager.Create(work.Path, work.Path, psShell.Id, 80, 25, historyId: "alpha");
        Assert.True(await WaitForAsync(ReadOutput, text => text.Contains("PS ")), "PowerShell 未启动");

        manager.Write(alpha.SessionId, Encoding.UTF8.GetBytes("\u001b[A"));
        await Task.Delay(300);
        manager.Write(alpha.SessionId, Encoding.UTF8.GetBytes("\r"));
        Assert.True(
            await WaitForAsync(ReadOutput, text => text.Contains("alpha-history-line")),
            "上箭头没有取回本终端的历史命令");

        manager.Write(alpha.SessionId, Encoding.UTF8.GetBytes("echo beta-session-only\r"));
        Assert.True(
            await WaitForAsync(ReadOutput, text => text.Contains("beta-session-only")),
            "会话内命令未执行");

        // 第二个终端使用另一个历史标识，不应看到第一个终端的命令
        lock (output)
            output.Clear();
        var beta = manager.Create(work.Path, work.Path, psShell.Id, 80, 25, historyId: "beta");
        Assert.True(await WaitForAsync(ReadOutput, text => text.Contains("PS ")), "PowerShell 未启动");
        manager.Write(beta.SessionId, Encoding.UTF8.GetBytes("\u001b[A"));
        await Task.Delay(300);
        manager.Write(beta.SessionId, Encoding.UTF8.GetBytes("\r"));
        await Task.Delay(800);
        string betaOutput = ReadOutput();
        Assert.DoesNotContain("alpha-history-line", betaOutput);
        Assert.DoesNotContain("beta-session-only", betaOutput);

        manager.Close(alpha.SessionId);
        manager.Close(beta.SessionId);

        string saved = File.ReadAllText(alphaFile);
        Assert.Contains("alpha-history-line", saved);
        Assert.Contains("beta-session-only", saved);
        string betaFile = Path.Combine(historyRoot.Path, "beta", "powershell_history.txt");
        if (File.Exists(betaFile))
        {
            string betaSaved = File.ReadAllText(betaFile);
            Assert.DoesNotContain("alpha-history-line", betaSaved);
            Assert.DoesNotContain("beta-session-only", betaSaved);
        }
    }

    [Fact]
    public async Task GitBash_HistoryFileIsIsolatedAndPersisted()
    {
        var bashShell = ShellCatalog.GetShells().FirstOrDefault(s => s.Id == "gitbash" && s.Available);
        if (bashShell is null)
            return;

        using var work = new TempDir();
        using var historyRoot = new TempDir();
        using var manager = new TerminalManager(historyRoot.Path);
        var output = new StringBuilder();
        manager.DataReceived += (_, data) =>
        {
            lock (output)
                output.Append(Encoding.UTF8.GetString(data));
        };
        string ReadOutput()
        {
            lock (output)
                return output.ToString();
        }

        string bashDir = Path.Combine(historyRoot.Path, "bash-a");
        Directory.CreateDirectory(bashDir);
        string histFile = Path.Combine(bashDir, "bash_history");
        File.WriteAllText(histFile, "echo bash-history-line\n", new UTF8Encoding(false));

        var info = manager.Create(work.Path, work.Path, "gitbash", 80, 25, historyId: "bash-a");
        Assert.True(await WaitForAsync(ReadOutput, text => text.Contains("$ ")), "Git Bash 未启动");

        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("\u001b[A"));
        await Task.Delay(400);
        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("\r"));
        Assert.True(
            await WaitForAsync(ReadOutput, text => text.Contains("bash-history-line")),
            "上箭头没有取回本终端的历史命令");

        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("echo bash-session-only\r"));
        Assert.True(
            await WaitForAsync(ReadOutput, text => text.Contains("bash-session-only")),
            "会话内命令未执行");
        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("exit\r"));
        await Task.Delay(1200);
        manager.Close(info.SessionId);

        string saved = File.ReadAllText(histFile);
        Assert.Contains("bash-history-line", saved);
        Assert.Contains("bash-session-only", saved);
    }

    [Fact]
    public async Task Cmd_ArrowUpRecallsPreviousCommand()
    {
        using var work = new TempDir();
        using var historyRoot = new TempDir();
        using var manager = new TerminalManager(historyRoot.Path);
        var output = new StringBuilder();
        manager.DataReceived += (_, data) =>
        {
            lock (output)
                output.Append(Encoding.UTF8.GetString(data));
        };
        string ReadOutput()
        {
            lock (output)
                return output.ToString();
        }

        var info = manager.Create(work.Path, work.Path, "cmd", 80, 25, historyId: "cmd-a");
        await Task.Delay(800);
        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("echo cmd-history-line\r"));
        Assert.True(await WaitForAsync(ReadOutput, text => text.Contains("cmd-history-line")), "命令未执行");

        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("\u001b[A"));
        await Task.Delay(300);
        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("\r"));
        Assert.True(
            await WaitForAsync(ReadOutput, text => CountOccurrences(text, "cmd-history-line") >= 4),
            "上箭头没有取回上一条命令");
        manager.Close(info.SessionId);
    }

    [Fact]
    public void HistoryKey_PathTraversalIsSanitized()
    {
        var shells = ShellCatalog.GetShells();
        var psShell = shells.FirstOrDefault(s => s.Id is "pwsh" or "powershell" && s.Available);
        if (psShell is null)
            return;

        using var work = new TempDir();
        using var parent = new TempDir();
        string historyRoot = Path.Combine(parent.Path, "history");
        using var manager = new TerminalManager(historyRoot);
        var info = manager.Create(work.Path, work.Path, psShell.Id, 80, 25, historyId: "../../escape");
        manager.Close(info.SessionId);

        Assert.False(Directory.Exists(Path.Combine(parent.Path, "escape")));
        string[] dirs = Directory.GetDirectories(historyRoot);
        Assert.Single(dirs);
        Assert.StartsWith(historyRoot, dirs[0]);
    }

    private static int CountOccurrences(string text, string needle)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(needle, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += needle.Length;
        }
        return count;
    }
}
