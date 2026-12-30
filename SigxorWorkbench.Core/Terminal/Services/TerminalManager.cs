using System.Text;
using SigxorWorkbench.Core.Terminal.Models;

namespace SigxorWorkbench.Core.Terminal.Services;

/// <summary>终端会话管理：创建 / 写入 / 调整尺寸 / 关闭，并把输出与退出事件抛给宿主。</summary>
public sealed class TerminalManager : IDisposable
{
    private sealed class Entry
    {
        public required ConPtySession Session { get; init; }
        public required TerminalSessionInfo Info { get; init; }
    }

    private readonly Dictionary<string, Entry> _sessions = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly string? _historyRootDirectory;
    private bool _disposed;

    public TerminalManager(string? historyRootDirectory = null)
    {
        _historyRootDirectory = historyRootDirectory;
    }

    /// <summary>某会话有新输出（后台线程回调）。</summary>
    public event Action<string, byte[]>? DataReceived;

    /// <summary>某会话的进程已退出（后台线程回调）。</summary>
    public event Action<string, int>? SessionExited;

    public List<TerminalSessionInfo> List()
    {
        lock (_gate)
            return _sessions.Values.Select(e => CloneWithState(e)).ToList();
    }

    public TerminalSessionInfo? GetInfo(string sessionId)
    {
        lock (_gate)
            return _sessions.TryGetValue(sessionId, out Entry? entry) ? CloneWithState(entry) : null;
    }

    public TerminalSessionInfo Create(
        string workspaceId,
        string workingDirectory,
        string? shellId,
        short cols,
        short rows,
        string? command = null,
        string? title = null,
        string? historyId = null)
    {
        ShellDefinition shell = ShellCatalog.Resolve(shellId);
        string sessionId = Guid.NewGuid().ToString("N");
        string? normalizedCommand = string.IsNullOrWhiteSpace(command) ? null : command.Trim();
        // 每个终端（窗格）拥有独立的历史文件；未指定时退化为会话级隔离
        string historyKey = string.IsNullOrWhiteSpace(historyId) ? sessionId : historyId.Trim();
        string? historyFile = TerminalHistory.PrepareFile(shell, historyKey, _historyRootDirectory);

        ConPtySession? session = null;
        session = ConPtySession.Start(
            sessionId,
            shell,
            workingDirectory,
            cols,
            rows,
            data => DataReceived?.Invoke(sessionId, data),
            code => OnSessionExited(sessionId, code),
            historyFile);

        var info = new TerminalSessionInfo
        {
            SessionId = sessionId,
            WorkspaceId = workspaceId,
            Title = !string.IsNullOrWhiteSpace(title)
                ? title!.Trim()
                : normalizedCommand is not null
                    ? FirstWord(normalizedCommand)
                    : shell.Name,
            ShellId = shell.Id,
            Command = normalizedCommand,
            Cols = cols,
            Rows = rows,
            ProcessId = session.ProcessId,
            Exited = session.Exited,
            ExitCode = session.ExitCode,
            CreatedAt = DateTimeOffset.Now.ToString("O"),
        };

        lock (_gate)
        {
            if (_disposed)
            {
                session.Dispose();
                throw new ObjectDisposedException(nameof(TerminalManager));
            }
            _sessions[sessionId] = new Entry { Session = session, Info = info };
        }

        // 启动命令通过伪控制台输入写入，与用户手输等价，不依赖具体 shell 的参数转义
        if (normalizedCommand is not null)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(BuildStartupInput(normalizedCommand));
            try
            {
                session.Write(bytes);
            }
            catch
            {
                // 写入失败时终端仍然可用，用户可手动输入
            }
        }

        return Clone(info);
    }

    public void Write(string sessionId, byte[] data)
    {
        ConPtySession? session = Find(sessionId);
        session?.Write(data);
    }

    public void Resize(string sessionId, short cols, short rows)
    {
        ConPtySession? session = Find(sessionId);
        if (session is null)
            return;
        session.Resize(cols, rows);
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out Entry? entry))
            {
                entry.Info.Cols = cols;
                entry.Info.Rows = rows;
            }
        }
    }

    public byte[] GetBuffer(string sessionId)
    {
        ConPtySession? session = Find(sessionId);
        return session?.GetBufferedOutput() ?? [];
    }

    /// <summary>某会话作业对象内的全部存活进程 ID（仅用于资源统计）。</summary>
    public int[] GetProcessIds(string sessionId)
    {
        ConPtySession? session = Find(sessionId);
        return session?.GetProcessIds() ?? [];
    }

    public bool Close(string sessionId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_sessions.Remove(sessionId, out entry))
                return false;
        }
        try
        {
            entry.Session.Dispose();
        }
        catch
        {
            // ignore
        }
        return true;
    }

    public void CloseByWorkspace(string workspaceId)
    {
        List<string> ids;
        lock (_gate)
        {
            ids = _sessions.Values
                .Where(e => string.Equals(e.Info.WorkspaceId, workspaceId, StringComparison.Ordinal))
                .Select(e => e.Info.SessionId)
                .ToList();
        }
        foreach (string id in ids)
            Close(id);
    }

    public void Dispose()
    {
        List<ConPtySession> sessions;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            sessions = _sessions.Values.Select(e => e.Session).ToList();
            _sessions.Clear();
        }
        foreach (ConPtySession session in sessions)
        {
            try { session.Dispose(); } catch { }
        }
    }

    private void OnSessionExited(string sessionId, int exitCode)
    {
        lock (_gate)
        {
            if (_sessions.TryGetValue(sessionId, out Entry? entry))
            {
                entry.Info.Exited = true;
                entry.Info.ExitCode = exitCode;
            }
        }
        try
        {
            SessionExited?.Invoke(sessionId, exitCode);
        }
        catch
        {
            // 回调异常不影响终端线程
        }
    }

    private ConPtySession? Find(string sessionId)
    {
        lock (_gate)
            return _sessions.TryGetValue(sessionId, out Entry? entry) ? entry.Session : null;
    }

    private static string BuildStartupInput(string command)
    {
        var lines = command.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder();
        foreach (string line in lines)
        {
            string trimmed = line.TrimEnd('\r');
            if (trimmed.Length == 0)
                continue;
            sb.Append(trimmed).Append("\r");
        }
        return sb.ToString();
    }

    private static string FirstWord(string command)
    {
        string first = command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? command;
        return first.Length > 24 ? first[..24] : first;
    }

    private static TerminalSessionInfo CloneWithState(Entry entry)
    {
        TerminalSessionInfo info = Clone(entry.Info);
        info.Busy = !info.Exited && entry.Session.HasActiveProcess();
        return info;
    }

    private static TerminalSessionInfo Clone(TerminalSessionInfo info) => new()
    {
        SessionId = info.SessionId,
        WorkspaceId = info.WorkspaceId,
        Title = info.Title,
        ShellId = info.ShellId,
        Command = info.Command,
        Cols = info.Cols,
        Rows = info.Rows,
        ProcessId = info.ProcessId,
        Exited = info.Exited,
        ExitCode = info.ExitCode,
        Busy = info.Busy,
        CreatedAt = info.CreatedAt,
    };
}
