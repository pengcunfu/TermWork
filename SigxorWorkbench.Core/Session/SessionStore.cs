using System.Text.Json;

namespace SigxorWorkbench.Core.Session;

/// <summary>会话状态（标签、分屏、打开文件、布局）由前端组织为 JSON，这里只负责校验与原子落盘。</summary>
public sealed class SessionStore
{
    private readonly string _path;
    private readonly object _gate = new();

    public SessionStore(string? path = null) => _path = path ?? AppPaths.SessionFile;

    public string? LoadRaw()
    {
        try
        {
            lock (_gate)
            {
                if (!File.Exists(_path))
                    return null;
                string raw = File.ReadAllText(_path);
                using var _ = JsonDocument.Parse(raw);
                return raw;
            }
        }
        catch
        {
            return null;
        }
    }

    public bool SaveRaw(string json)
    {
        try
        {
            using (JsonDocument.Parse(json)) { }
            lock (_gate)
            {
                AtomicFile.WriteAllText(_path, json);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }
}
