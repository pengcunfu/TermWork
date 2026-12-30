namespace SigxorWorkbench.Core.Terminal.Models;

public sealed class TerminalSessionInfo
{
    public string SessionId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ShellId { get; set; } = "";
    public string? Command { get; set; }
    public short Cols { get; set; }
    public short Rows { get; set; }
    public int ProcessId { get; set; }
    public bool Exited { get; set; }
    public int? ExitCode { get; set; }
    /// <summary>是否仍有子进程在运行（即 shell 内正在执行命令或任务）。</summary>
    public bool Busy { get; set; }
    public string CreatedAt { get; set; } = "";
}

/// <summary>可用的本机 shell 定义。</summary>
public sealed class ShellDefinition
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Executable { get; set; } = "";
    public string Arguments { get; set; } = "";
    public bool Available { get; set; }
    public bool UnixLike { get; set; }
}
