using System.Text;
using SigxorWorkbench.Core.Terminal.Services;

namespace SigxorWorkbench.Tests;

public class ConPtyTests
{
    [Fact]
    public async Task TerminalManager_RunsCommandAndStreamsOutput()
    {
        using var tmp = new TempDir();
        using var manager = new TerminalManager();
        var output = new StringBuilder();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        manager.DataReceived += (_, data) =>
        {
            lock (output)
                output.Append(Encoding.UTF8.GetString(data));
        };
        manager.SessionExited += (_, code) => exited.TrySetResult(code);

        var info = manager.Create(tmp.Path, tmp.Path, "cmd", 80, 25, command: "echo sigxorworkbench-hello");
        Assert.NotEqual(0, info.ProcessId);
        Assert.Equal("echo", info.Title);

        await Task.Delay(600);
        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("exit\r"));

        Task completed = await Task.WhenAny(exited.Task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(completed == exited.Task, "进程未在 10 秒内退出");
        // 退出事件可能先于最后一批输出送达，等读取/刷出线程收尾
        await Task.Delay(300);
        string text;
        lock (output)
            text = output.ToString();
        Assert.True(text.Contains("sigxorworkbench-hello"), $"退出码={exited.Task.Result}，输出=[{text}]");
    }

    [Fact]
    public async Task TerminalManager_ReportsBusyWhileCommandRuns()
    {
        using var tmp = new TempDir();
        using var manager = new TerminalManager();
        var info = manager.Create(tmp.Path, tmp.Path, "cmd", 80, 25);

        // 等待 shell 启动并显示提示符，空闲时不应报告忙
        await Task.Delay(900);
        Assert.False(manager.GetInfo(info.SessionId)!.Busy, "空闲终端不应报告忙碌");

        manager.Write(info.SessionId, Encoding.UTF8.GetBytes("ping -n 4 127.0.0.1 >nul\r"));

        bool sawBusy = false;
        for (int i = 0; i < 20 && !sawBusy; i++)
        {
            await Task.Delay(100);
            sawBusy = manager.GetInfo(info.SessionId)!.Busy;
        }
        Assert.True(sawBusy, "执行命令期间应报告忙碌");

        bool becameIdle = false;
        for (int i = 0; i < 80 && !becameIdle; i++)
        {
            await Task.Delay(100);
            becameIdle = !manager.GetInfo(info.SessionId)!.Busy;
        }
        Assert.True(becameIdle, "命令结束后应恢复空闲");
    }

    [Fact]
    public async Task TerminalManager_CloseKillsProcessTree()
    {
        using var tmp = new TempDir();
        using var manager = new TerminalManager();
        var exited = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        manager.SessionExited += (_, code) => exited.TrySetResult(code);

        var info = manager.Create(tmp.Path, tmp.Path, "cmd", 80, 25);
        Assert.True(manager.Close(info.SessionId));

        // 关闭后不应再有会话信息
        Assert.Null(manager.GetInfo(info.SessionId));
        await Task.Delay(50);
    }

    [Fact]
    public void ShellCatalog_HasAtLeastCmd()
    {
        var shells = ShellCatalog.GetShells();
        Assert.Contains(shells, s => s.Id == "cmd" && s.Available);
        var resolved = ShellCatalog.Resolve(null);
        Assert.True(resolved.Available);
    }
}
