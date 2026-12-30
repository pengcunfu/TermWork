namespace SigxorWorkbench.Core.Resources.Models;

/// <summary>单个进程的资源占用。</summary>
public sealed class ResourceProcessInfo
{
    public int Pid { get; set; }
    public string Name { get; set; } = "";
    /// <summary>CPU 占用百分比（100% 表示占满全部核心）。</summary>
    public double CpuPercent { get; set; }
    /// <summary>工作集内存（字节）。</summary>
    public long MemoryBytes { get; set; }
    /// <summary>提交的私有内存（字节）。</summary>
    public long PrivateBytes { get; set; }
    public int ThreadCount { get; set; }
}

/// <summary>按归属分组的进程（主程序 / 界面渲染 / 其他子进程）。</summary>
public sealed class ResourceProcessGroup
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public double CpuPercent { get; set; }
    public long MemoryBytes { get; set; }
    public long PrivateBytes { get; set; }
    public int ProcessCount { get; set; }
    public List<ResourceProcessInfo> Processes { get; set; } = [];
}

/// <summary>一个终端会话（含其作业对象内整棵进程树）的资源占用。</summary>
public sealed class TerminalResourceUsage
{
    public string SessionId { get; set; } = "";
    public string WorkspaceId { get; set; } = "";
    public string Title { get; set; } = "";
    public string ShellId { get; set; } = "";
    public int ProcessId { get; set; }
    /// <summary>是否有命令/任务正在运行（空闲 shell 为 false）。</summary>
    public bool Busy { get; set; }
    public double CpuPercent { get; set; }
    public long MemoryBytes { get; set; }
    public long PrivateBytes { get; set; }
    public int ProcessCount { get; set; }
    public List<ResourceProcessInfo> Processes { get; set; } = [];
}

/// <summary>整机资源概况，用于对照本软件占用。</summary>
public sealed class SystemResourceInfo
{
    public double CpuPercent { get; set; }
    public int CpuCount { get; set; }
    public long TotalMemoryBytes { get; set; }
    public long AvailableMemoryBytes { get; set; }
    public long UsedMemoryBytes { get; set; }
    public double MemoryUsedPercent { get; set; }
}

/// <summary>一次资源采样快照。</summary>
public sealed class ResourceSnapshot
{
    public string Timestamp { get; set; } = "";
    /// <summary>本软件全部进程 CPU 合计（100% 表示占满全部核心）。</summary>
    public double CpuPercent { get; set; }
    public long MemoryBytes { get; set; }
    public long PrivateBytes { get; set; }
    public int ProcessCount { get; set; }
    public SystemResourceInfo System { get; set; } = new();
    public List<ResourceProcessGroup> Groups { get; set; } = [];
    public List<TerminalResourceUsage> Terminals { get; set; } = [];
}

/// <summary>释放内存（回收工作集）的结果。</summary>
public sealed class ResourceTrimResult
{
    public bool Ok { get; set; }
    public int TrimmedProcesses { get; set; }
    public long FreedBytes { get; set; }
}
