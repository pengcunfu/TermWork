using System.Diagnostics;
using System.Runtime.InteropServices;
using SigxorWorkbench.Core.Resources.Models;
using SigxorWorkbench.Core.Resources.Native;
using SigxorWorkbench.Core.Terminal.Models;
using SigxorWorkbench.Core.Terminal.Services;

namespace SigxorWorkbench.Core.Resources.Services;

/// <summary>
/// 采集本软件（宿主进程 + WebView2 界面进程 + 各终端的进程树）的资源占用。
/// CPU 通过两次采样之间的处理器时间差计算，因此第一次调用结果为 0，稍后再采样即可得到真实值。
/// </summary>
public sealed class ResourceMonitorService
{
    private readonly TerminalManager _terminals;
    private readonly object _gate = new();
    private readonly Dictionary<int, CpuSample> _lastCpu = new();
    private SystemCpuSample? _lastSystem;

    private readonly record struct CpuSample(long CpuTicks, long Timestamp);
    private readonly record struct SystemCpuSample(long Timestamp, long Idle, long Kernel, long User);
    private readonly record struct ProcStats(
        int Pid, string Name, double CpuPercent, long MemoryBytes, long PrivateBytes, int Threads, long CpuTicks, long Timestamp);

    public ResourceMonitorService(TerminalManager terminals)
    {
        _terminals = terminals;
    }

    public ResourceSnapshot Snapshot()
    {
        lock (_gate)
        {
            int cores = Math.Max(1, Environment.ProcessorCount);
            int rootPid = Environment.ProcessId;
            long now = Stopwatch.GetTimestamp();
            double frequency = Stopwatch.Frequency;

            List<ResourceNative.ProcessEntry> entries = ResourceNative.EnumerateProcesses();
            var nameByPid = new Dictionary<int, string>();
            var children = new Dictionary<int, List<int>>();
            foreach (ResourceNative.ProcessEntry entry in entries)
            {
                nameByPid[entry.Pid] = entry.Name;
                if (entry.ParentPid != 0 && entry.ParentPid != entry.Pid && entry.Pid != entry.ParentPid)
                {
                    if (!children.TryGetValue(entry.ParentPid, out List<int>? list))
                    {
                        list = [];
                        children[entry.ParentPid] = list;
                    }
                    list.Add(entry.Pid);
                }
            }

            // 终端会话 -> 作业对象内的进程 ID
            var sessions = _terminals.List().Where(s => !s.Exited).ToList();
            var terminalByPid = new Dictionary<int, string>();
            var sessionPids = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
            foreach (TerminalSessionInfo session in sessions)
            {
                var pids = new HashSet<int>(_terminals.GetProcessIds(session.SessionId));
                if (session.ProcessId > 0)
                    pids.Add(session.ProcessId);
                sessionPids[session.SessionId] = pids;
                foreach (int pid in pids)
                    terminalByPid[pid] = session.SessionId;
            }

            // 候选进程：宿主进程的全部后代（含 WebView2、终端进程）+ 终端作业对象中的进程
            var candidates = new HashSet<int> { rootPid };
            CollectDescendants(children, rootPid, candidates);
            foreach (int pid in terminalByPid.Keys)
                candidates.Add(pid);

            var stats = new Dictionary<int, ProcStats>();
            foreach (int pid in candidates)
            {
                Process? process = null;
                try
                {
                    process = Process.GetProcessById(pid);
                    long cpuTicks = process.TotalProcessorTime.Ticks;
                    long memory = process.WorkingSet64;
                    long privateBytes = process.PrivateMemorySize64;
                    int threads = 0;
                    try { threads = process.Threads.Count; } catch { }
                    string name = nameByPid.TryGetValue(pid, out string? n) && !string.IsNullOrWhiteSpace(n)
                        ? n
                        : SafeName(process);

                    double cpuPercent = 0;
                    if (_lastCpu.TryGetValue(pid, out CpuSample prev))
                    {
                        double elapsed = (now - prev.Timestamp) / frequency;
                        if (elapsed > 0.05)
                        {
                            double cpuSeconds = (cpuTicks - prev.CpuTicks) / 1e7;
                            cpuPercent = Math.Clamp(cpuSeconds / elapsed / cores * 100.0, 0, 100);
                        }
                    }

                    stats[pid] = new ProcStats(pid, name, cpuPercent, memory, privateBytes, threads, cpuTicks, now);
                }
                catch
                {
                    // 进程已退出或无权限访问，跳过
                }
                finally
                {
                    process?.Dispose();
                }
            }

            _lastCpu.Clear();
            foreach (ProcStats s in stats.Values)
                _lastCpu[s.Pid] = new CpuSample(s.CpuTicks, s.Timestamp);

            var host = NewGroup("host", "主程序");
            var ui = NewGroup("ui", "界面渲染 (WebView2)");
            var other = NewGroup("other", "其他子进程");

            var terminalUsage = new Dictionary<string, TerminalResourceUsage>(StringComparer.Ordinal);
            foreach (TerminalSessionInfo session in sessions)
            {
                terminalUsage[session.SessionId] = new TerminalResourceUsage
                {
                    SessionId = session.SessionId,
                    WorkspaceId = session.WorkspaceId,
                    Title = session.Title,
                    ShellId = session.ShellId,
                    ProcessId = session.ProcessId,
                    Busy = session.Busy,
                };
            }

            foreach (ProcStats s in stats.Values.OrderByDescending(s => s.MemoryBytes))
            {
                var info = new ResourceProcessInfo
                {
                    Pid = s.Pid,
                    Name = s.Name,
                    CpuPercent = s.CpuPercent,
                    MemoryBytes = s.MemoryBytes,
                    PrivateBytes = s.PrivateBytes,
                    ThreadCount = s.Threads,
                };

                if (terminalByPid.TryGetValue(s.Pid, out string? sessionId)
                    && terminalUsage.TryGetValue(sessionId, out TerminalResourceUsage? usage))
                {
                    usage.Processes.Add(info);
                    usage.CpuPercent += s.CpuPercent;
                    usage.MemoryBytes += s.MemoryBytes;
                    usage.PrivateBytes += s.PrivateBytes;
                    usage.ProcessCount += 1;
                }
                else if (s.Pid == rootPid)
                {
                    AddToGroup(host, info);
                }
                else if (IsWebViewProcess(s.Name))
                {
                    AddToGroup(ui, info);
                }
                else
                {
                    AddToGroup(other, info);
                }
            }

            foreach (TerminalResourceUsage usage in terminalUsage.Values)
            {
                usage.Processes.Sort((a, b) => b.MemoryBytes.CompareTo(a.MemoryBytes));
            }

            var snapshot = new ResourceSnapshot
            {
                Timestamp = DateTimeOffset.Now.ToString("O"),
                System = SampleSystem(cores, now, frequency),
                Groups = [host, ui, other],
                Terminals = terminalUsage.Values
                    .OrderByDescending(t => t.MemoryBytes)
                    .ThenByDescending(t => t.CpuPercent)
                    .ToList(),
            };

            foreach (ResourceProcessGroup group in snapshot.Groups)
            {
                snapshot.CpuPercent += group.CpuPercent;
                snapshot.MemoryBytes += group.MemoryBytes;
                snapshot.PrivateBytes += group.PrivateBytes;
                snapshot.ProcessCount += group.ProcessCount;
            }
            foreach (TerminalResourceUsage usage in snapshot.Terminals)
            {
                snapshot.CpuPercent += usage.CpuPercent;
                snapshot.MemoryBytes += usage.MemoryBytes;
                snapshot.PrivateBytes += usage.PrivateBytes;
                snapshot.ProcessCount += usage.ProcessCount;
            }
            snapshot.CpuPercent = Math.Round(Math.Min(snapshot.CpuPercent, 100 * cores), 2);
            return snapshot;
        }
    }

    /// <summary>
    /// 回收主程序与 WebView2 进程的工作集，把暂时不用的内存页交还系统。
    /// 不会触及终端内的 shell / 命令进程，避免影响正在运行的任务。
    /// </summary>
    public ResourceTrimResult TrimMemory()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);

        int rootPid = Environment.ProcessId;
        List<ResourceNative.ProcessEntry> entries = ResourceNative.EnumerateProcesses();
        var children = new Dictionary<int, List<int>>();
        var nameByPid = new Dictionary<int, string>();
        foreach (ResourceNative.ProcessEntry entry in entries)
        {
            nameByPid[entry.Pid] = entry.Name;
            if (entry.ParentPid != 0 && entry.ParentPid != entry.Pid)
            {
                if (!children.TryGetValue(entry.ParentPid, out List<int>? list))
                {
                    list = [];
                    children[entry.ParentPid] = list;
                }
                list.Add(entry.Pid);
            }
        }

        var targets = new HashSet<int> { rootPid };
        CollectDescendants(children, rootPid, targets);
        targets.RemoveWhere(pid => pid != rootPid && !IsWebViewProcess(nameByPid.TryGetValue(pid, out string? n) ? n : ""));

        int trimmed = 0;
        long freed = 0;
        foreach (int pid in targets)
        {
            long before = WorkingSetOf(pid);
            IntPtr handle = ResourceNative.OpenProcess(
                ResourceNative.PROCESS_QUERY_INFORMATION | ResourceNative.PROCESS_SET_QUOTA, false, pid);
            bool ownHandle = handle != IntPtr.Zero;
            if (!ownHandle && pid == rootPid)
            {
                try
                {
                    using Process self = Process.GetCurrentProcess();
                    handle = self.Handle;
                }
                catch
                {
                    continue;
                }
            }
            if (handle == IntPtr.Zero)
                continue;
            try
            {
                bool ok = ResourceNative.EmptyWorkingSet(handle);
                if (!ok)
                    ok = ResourceNative.SetProcessWorkingSetSize(handle, new IntPtr(-1), new IntPtr(-1));
                if (ok)
                {
                    trimmed++;
                    long after = WorkingSetOf(pid);
                    if (before > after)
                        freed += before - after;
                }
            }
            catch
            {
                // 忽略单个进程失败
            }
            finally
            {
                if (ownHandle)
                    ResourceNative.CloseHandle(handle);
            }
        }

        return new ResourceTrimResult { Ok = trimmed > 0, TrimmedProcesses = trimmed, FreedBytes = freed };
    }

    private SystemResourceInfo SampleSystem(int cores, long now, double frequency)
    {
        var info = new SystemResourceInfo { CpuCount = cores };
        var memory = new ResourceNative.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<ResourceNative.MEMORYSTATUSEX>(),
        };
        if (ResourceNative.GlobalMemoryStatusEx(ref memory))
        {
            info.TotalMemoryBytes = (long)memory.ullTotalPhys;
            info.AvailableMemoryBytes = (long)memory.ullAvailPhys;
            info.UsedMemoryBytes = Math.Max(0, info.TotalMemoryBytes - info.AvailableMemoryBytes);
            info.MemoryUsedPercent = info.TotalMemoryBytes > 0
                ? Math.Round((double)info.UsedMemoryBytes / info.TotalMemoryBytes * 100, 1)
                : 0;
        }

        if (ResourceNative.GetSystemTimes(out ResourceNative.FILETIME idle, out ResourceNative.FILETIME kernel, out ResourceNative.FILETIME user))
        {
            var sample = new SystemCpuSample(now, idle.ToInt64(), kernel.ToInt64(), user.ToInt64());
            if (_lastSystem is { } prev)
            {
                double elapsed = (now - prev.Timestamp) / frequency;
                long deltaIdle = sample.Idle - prev.Idle;
                long deltaKernel = sample.Kernel - prev.Kernel;
                long deltaUser = sample.User - prev.User;
                long deltaTotal = deltaKernel + deltaUser;
                if (elapsed > 0.05 && deltaTotal > 0 && deltaIdle >= 0)
                    info.CpuPercent = Math.Clamp((1.0 - (double)deltaIdle / deltaTotal) * 100.0, 0, 100);
            }
            _lastSystem = sample;
        }
        return info;
    }

    private static void CollectDescendants(Dictionary<int, List<int>> children, int root, HashSet<int> result)
    {
        var queue = new Queue<int>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            int current = queue.Dequeue();
            if (!children.TryGetValue(current, out List<int>? list))
                continue;
            foreach (int child in list)
            {
                if (result.Add(child))
                    queue.Enqueue(child);
            }
        }
    }

    private static bool IsWebViewProcess(string name)
    {
        if (string.IsNullOrEmpty(name))
            return false;
        return name.Contains("webview2", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("msedge", StringComparison.OrdinalIgnoreCase);
    }

    private static ResourceProcessGroup NewGroup(string key, string label) => new() { Key = key, Label = label };

    private static void AddToGroup(ResourceProcessGroup group, ResourceProcessInfo info)
    {
        group.Processes.Add(info);
        group.CpuPercent += info.CpuPercent;
        group.MemoryBytes += info.MemoryBytes;
        group.PrivateBytes += info.PrivateBytes;
        group.ProcessCount += 1;
    }

    private static string SafeName(Process process)
    {
        try { return process.ProcessName; }
        catch { return "process"; }
    }

    private static long WorkingSetOf(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return p.WorkingSet64;
        }
        catch
        {
            return 0;
        }
    }
}
