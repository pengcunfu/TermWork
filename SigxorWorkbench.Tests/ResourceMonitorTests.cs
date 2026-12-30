using SigxorWorkbench.Core.Resources.Services;
using SigxorWorkbench.Core.Terminal.Services;

namespace SigxorWorkbench.Tests;

public class ResourceMonitorTests
{
    [Fact]
    public void Snapshot_ReportsHostAndTerminalUsage()
    {
        using var tmp = new TempDir();
        using var manager = new TerminalManager();
        var monitor = new ResourceMonitorService(manager);
        var info = manager.Create(tmp.Path, tmp.Path, "cmd", 80, 25);

        // 等待 shell 进程启动并进入作业对象
        Thread.Sleep(700);
        var first = monitor.Snapshot();

        Assert.True(first.ProcessCount >= 1);
        Assert.True(first.MemoryBytes > 0);
        Assert.True(first.System.TotalMemoryBytes > 0);
        Assert.Equal(Environment.ProcessorCount, first.System.CpuCount);
        Assert.Contains(first.Groups, g =>
            g.Key == "host" && g.Processes.Any(p => p.Pid == Environment.ProcessId));

        var terminal = Assert.Single(first.Terminals);
        Assert.Equal(info.SessionId, terminal.SessionId);
        Assert.True(terminal.ProcessCount >= 1, "终端作业对象内应至少包含根 shell 进程");
        Assert.True(terminal.MemoryBytes > 0);
        Assert.Contains(terminal.Processes, p => p.Pid == info.ProcessId);

        // 第二次采样用于验证 CPU 差值计算路径不会抛异常
        Thread.Sleep(300);
        var second = monitor.Snapshot();
        Assert.True(second.CpuPercent >= 0);
        Assert.InRange(second.System.CpuPercent, 0, 100);
        Assert.Contains(second.Terminals, t => t.SessionId == info.SessionId);
    }

    [Fact]
    public void TrimMemory_ReturnsResult()
    {
        using var manager = new TerminalManager();
        var monitor = new ResourceMonitorService(manager);

        var result = monitor.TrimMemory();
        Assert.True(result.TrimmedProcesses >= 1);
        Assert.True(result.FreedBytes >= 0);
    }
}
