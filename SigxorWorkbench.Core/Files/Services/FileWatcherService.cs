namespace SigxorWorkbench.Core.Files.Services;

/// <summary>
/// 每个工作空间一个 FileSystemWatcher：过滤忽略目录，防抖后把受影响的目录（以及 Git 变更标记）抛给宿主。
/// </summary>
public sealed class FileWatcherService : IDisposable
{
    public sealed class ChangeEvent
    {
        public string WorkspaceId { get; set; } = "";
        public List<string> Dirs { get; set; } = [];
        public bool Full { get; set; }
        public bool Git { get; set; }
    }

    private sealed class Entry : IDisposable
    {
        public required FileSystemWatcher Watcher { get; init; }
        public required Timer Timer { get; init; }
        public required string Root { get; init; }
        public required string WorkspaceId { get; init; }
        public readonly object Gate = new();
        public readonly HashSet<string> Dirs = new(StringComparer.OrdinalIgnoreCase);
        public bool Full;
        public bool Git;

        public void Dispose()
        {
            try { Watcher.EnableRaisingEvents = false; } catch { }
            try { Watcher.Dispose(); } catch { }
            try { Timer.Dispose(); } catch { }
        }
    }

    private static readonly HashSet<string> GitInterestingFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "index", "HEAD", "MERGE_HEAD", "ORIG_HEAD", "FETCH_HEAD", "CHERRY_PICK_HEAD",
        "REVERT_HEAD", "packed-refs", "COMMIT_EDITMSG",
    };

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private bool _disposed;

    public event Action<ChangeEvent>? Changed;

    public void Watch(string workspaceId, string root)
    {
        Unwatch(workspaceId);
        if (!Directory.Exists(root))
            return;

        var watcher = new FileSystemWatcher(root)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
            InternalBufferSize = 64 * 1024,
        };

        Entry? entry = null;
        Timer? timer = null;
        timer = new Timer(_ => Flush(entry!), null, Timeout.Infinite, Timeout.Infinite);
        entry = new Entry
        {
            Watcher = watcher,
            Timer = timer,
            Root = Path.GetFullPath(root),
            WorkspaceId = workspaceId,
        };

        watcher.Changed += (_, e) => Record(entry, e.FullPath, isDir: false);
        watcher.Created += (_, e) => Record(entry, e.FullPath, isDir: false);
        watcher.Deleted += (_, e) => Record(entry, e.FullPath, isDir: false);
        watcher.Renamed += (_, e) =>
        {
            Record(entry, e.OldFullPath, isDir: false);
            Record(entry, e.FullPath, isDir: false);
        };
        watcher.Error += (_, _) =>
        {
            lock (entry.Gate)
            {
                entry.Full = true;
                entry.Git = true;
            }
            try { entry.Timer.Change(400, Timeout.Infinite); } catch { }
        };

        watcher.EnableRaisingEvents = true;

        lock (_gate)
        {
            if (_disposed)
            {
                entry.Dispose();
                return;
            }
            _entries[workspaceId] = entry;
        }
    }

    public void Unwatch(string workspaceId)
    {
        Entry? entry;
        lock (_gate)
        {
            if (!_entries.Remove(workspaceId, out entry))
                return;
        }
        entry.Dispose();
    }

    public void Dispose()
    {
        List<Entry> entries;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            entries = _entries.Values.ToList();
            _entries.Clear();
        }
        foreach (Entry entry in entries)
            entry.Dispose();
    }

    private static void Record(Entry entry, string fullPath, bool isDir)
    {
        try
        {
            string rel = WorkspaceFileService.ToRelative(entry.Root, fullPath);
            string[] segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // .git 内部事件只关心会改变仓库状态的文件
            int gitIndex = Array.FindIndex(segments, s => string.Equals(s, ".git", StringComparison.OrdinalIgnoreCase));
            if (gitIndex >= 0)
            {
                if (segments.Length > gitIndex + 1)
                {
                    string inside = segments[gitIndex + 1];
                    string last = segments[^1];
                    bool interesting = GitInterestingFiles.Contains(inside)
                        || string.Equals(inside, "refs", StringComparison.OrdinalIgnoreCase)
                        || GitInterestingFiles.Contains(last);
                    if (interesting)
                    {
                        lock (entry.Gate)
                            entry.Git = true;
                        try { entry.Timer.Change(400, Timeout.Infinite); } catch { }
                    }
                }
                return;
            }

            // 忽略目录（node_modules / dist / build ...）内的事件
            foreach (string segment in segments)
            {
                if (WorkspaceFileService.IgnoredNames.Contains(segment))
                    return;
            }

            string dirRel = segments.Length <= 1 ? "" : string.Join('/', segments[..^1]);
            lock (entry.Gate)
            {
                if (entry.Dirs.Count >= 60)
                    entry.Full = true;
                else
                    entry.Dirs.Add(dirRel);
            }
            try { entry.Timer.Change(400, Timeout.Infinite); } catch { }
        }
        catch
        {
            // 路径解析异常时忽略该事件
        }
    }

    private void Flush(Entry entry)
    {
        ChangeEvent? evt = null;
        lock (entry.Gate)
        {
            if (entry.Dirs.Count == 0 && !entry.Full && !entry.Git)
                return;
            evt = new ChangeEvent
            {
                WorkspaceId = entry.WorkspaceId,
                Dirs = entry.Dirs.ToList(),
                Full = entry.Full,
                Git = entry.Git,
            };
            entry.Dirs.Clear();
            entry.Full = false;
            entry.Git = false;
        }
        try
        {
            Changed?.Invoke(evt);
        }
        catch
        {
            // 回调异常不影响监听
        }
    }
}
