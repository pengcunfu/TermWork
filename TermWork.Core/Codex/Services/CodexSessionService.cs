using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TermWork.Core.Codex.Models;

namespace TermWork.Core.Codex.Services;

/// <summary>
/// 读取 / 管理 Codex CLI 会话记录（~/.codex/sessions/YYYY/MM/DD/rollout-*.jsonl）。
/// 与 Codex CLI、桌面端共用同一份会话目录，按 rollout 头部 session_meta 中的 cwd 归属到工作空间。
/// </summary>
public sealed class CodexSessionService
{
    // 只扫描头部即可拿到 session_meta 与首条用户消息，避免整文件解析大 rollout
    private const int HeadScanChars = 1024 * 1024;

    private static readonly Regex SessionIdPattern = new(@"^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    private readonly string _codexHome;
    private readonly string _sessionsRoot;
    private readonly string _indexFile;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    private long _indexLength = -1;
    private long _indexMtimeTicks = -1;
    private Dictionary<string, string> _indexTitles = new(StringComparer.OrdinalIgnoreCase);

    private sealed class CacheEntry
    {
        public long Length;
        public long MtimeTicks;
        public SessionMeta Meta = null!;
    }

    private sealed class SessionMeta
    {
        public string? SessionId;
        public string? Cwd;
        public string? Originator;
        public string? Source;
        public string? FirstPrompt;
    }

    public CodexSessionService(string? codexHome = null)
    {
        _codexHome = codexHome ?? DefaultCodexHome();
        _sessionsRoot = Path.Combine(_codexHome, "sessions");
        _indexFile = Path.Combine(_codexHome, "session_index.jsonl");
    }

    /// <summary>遵循 CODEX_HOME，默认 ~/.codex。</summary>
    public static string DefaultCodexHome()
    {
        string? configured = Environment.GetEnvironmentVariable("CODEX_HOME");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".codex");
    }

    /// <summary>列出某个工作空间下的全部 Codex 会话，按最近更新时间倒序。</summary>
    public List<CodexSessionInfo> List(string workspacePath)
    {
        string? workspace = NormalizePath(workspacePath);
        if (workspace is null || !Directory.Exists(_sessionsRoot))
            return [];

        Dictionary<string, string> titles = LoadIndexTitles();
        var result = new List<CodexSessionInfo>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(_sessionsRoot, "rollout-*.jsonl", SearchOption.AllDirectories))
            {
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists || info.Length == 0)
                        continue;
                }
                catch
                {
                    continue;
                }

                SessionMeta? meta = ReadMeta(file, info.Length, info.LastWriteTimeUtc.Ticks);
                if (meta is null || string.IsNullOrWhiteSpace(meta.SessionId))
                    continue;
                if (!PathsEqual(meta.Cwd, workspace))
                    continue;

                string prompt = CleanText(meta.FirstPrompt, 400);
                string title = titles.TryGetValue(meta.SessionId, out string? threadName) && !string.IsNullOrWhiteSpace(threadName)
                    ? threadName.Trim()
                    : !string.IsNullOrWhiteSpace(prompt)
                        ? CleanText(prompt, 100)
                        : "未命名会话";
                if (title.Length > 120)
                    title = title[..120] + "…";

                result.Add(new CodexSessionInfo
                {
                    SessionId = meta.SessionId,
                    Title = title,
                    Prompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt,
                    Originator = string.IsNullOrWhiteSpace(meta.Originator) ? null : meta.Originator,
                    Source = string.IsNullOrWhiteSpace(meta.Source) ? null : meta.Source,
                    UpdatedAt = info.LastWriteTimeUtc.ToString("O"),
                    SizeBytes = info.Length,
                });
            }
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
        catch (IOException)
        {
            // 目录被并发删除/占用时返回已读到的部分
        }

        result.Sort((a, b) => string.CompareOrdinal(b.UpdatedAt, a.UpdatedAt));
        return result;
    }

    /// <summary>删除会话 rollout 文件，并从 session_index.jsonl 中移除对应标题记录。</summary>
    public bool Delete(string workspacePath, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !SessionIdPattern.IsMatch(sessionId))
            throw new InvalidOperationException("无效的会话 ID");

        string? workspace = NormalizePath(workspacePath);
        if (workspace is null || !Directory.Exists(_sessionsRoot))
            return false;

        string? target = null;
        try
        {
            foreach (string file in Directory.EnumerateFiles(_sessionsRoot, "*.jsonl", SearchOption.AllDirectories))
            {
                if (!Path.GetFileNameWithoutExtension(file).EndsWith(sessionId, StringComparison.OrdinalIgnoreCase))
                    continue;
                string full = Path.GetFullPath(file);
                if (!IsUnderRoot(full))
                    continue;
                SessionMeta? meta = ReadFirstLineMeta(full);
                if (meta is null
                    || !string.Equals(meta.SessionId, sessionId, StringComparison.OrdinalIgnoreCase)
                    || !PathsEqual(meta.Cwd, workspace))
                {
                    continue;
                }
                target = full;
                break;
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        if (target is null)
            return false;

        try
        {
            File.Delete(target);
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        lock (_cacheGate)
            _cache.Remove(target);
        RemoveFromIndex(sessionId);
        return true;
    }

    private SessionMeta? ReadMeta(string file, long length, long mtimeTicks)
    {
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(file, out CacheEntry? cached)
                && cached.Length == length
                && cached.MtimeTicks == mtimeTicks)
            {
                return cached.Meta;
            }
        }

        SessionMeta? meta = ParseFile(file);
        if (meta is null)
            return null;

        lock (_cacheGate)
        {
            _cache[file] = new CacheEntry { Length = length, MtimeTicks = mtimeTicks, Meta = meta };
        }
        return meta;
    }

    private static SessionMeta? ParseFile(string file)
    {
        var meta = new SessionMeta();
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 64 * 1024);
            int chars = 0;
            string? firstLine = reader.ReadLine();
            if (firstLine is null)
                return null;
            chars += firstLine.Length + 1;
            ParseLine(firstLine, meta, isFirstLine: true);

            while (chars < HeadScanChars && reader.ReadLine() is { } line)
            {
                chars += line.Length + 1;
                if (line.Contains("\"user_message\"", StringComparison.Ordinal))
                    ParseLine(line, meta, isFirstLine: false);
                if (meta.FirstPrompt is not null)
                    break;
            }
        }
        catch (IOException)
        {
            // 会话正在写入时可能被占用，返回已解析到的字段
        }
        catch (UnauthorizedAccessException)
        {
            // ignore
        }
        return string.IsNullOrWhiteSpace(meta.SessionId) ? null : meta;
    }

    private static SessionMeta? ReadFirstLineMeta(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 16 * 1024);
            string? firstLine = reader.ReadLine();
            if (firstLine is null)
                return null;
            var meta = new SessionMeta();
            ParseLine(firstLine, meta, isFirstLine: true);
            return string.IsNullOrWhiteSpace(meta.SessionId) ? null : meta;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void ParseLine(string line, SessionMeta meta, bool isFirstLine)
    {
        if (line.Length == 0)
            return;
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            if (isFirstLine)
            {
                if (GetString(root, "type") != "session_meta")
                    return;
                if (!root.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object)
                    return;
                meta.SessionId = GetString(payload, "session_id") ?? GetString(payload, "id");
                meta.Cwd = GetString(payload, "cwd");
                meta.Originator = GetString(payload, "originator");
                meta.Source = GetString(payload, "source");
                return;
            }

            if (GetString(root, "type") != "event_msg")
                return;
            if (!root.TryGetProperty("payload", out JsonElement eventPayload) || eventPayload.ValueKind != JsonValueKind.Object)
                return;
            if (GetString(eventPayload, "type") != "user_message")
                return;
            string? message = GetString(eventPayload, "message");
            if (!string.IsNullOrWhiteSpace(message))
                meta.FirstPrompt = message;
        }
        catch (JsonException)
        {
            // 损坏或截断的行忽略
        }
    }

    private Dictionary<string, string> LoadIndexTitles()
    {
        try
        {
            if (!File.Exists(_indexFile))
            {
                lock (_cacheGate)
                {
                    _indexLength = -1;
                    _indexMtimeTicks = -1;
                    _indexTitles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                }
                return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }
            var info = new FileInfo(_indexFile);
            long length = info.Length;
            long mtimeTicks = info.LastWriteTimeUtc.Ticks;
            lock (_cacheGate)
            {
                if (_indexLength == length && _indexMtimeTicks == mtimeTicks)
                    return _indexTitles;
            }

            var titles = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var stream = new FileStream(_indexFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, Encoding.UTF8, true, 16 * 1024);
            while (reader.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                try
                {
                    using JsonDocument document = JsonDocument.Parse(line);
                    JsonElement root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object)
                        continue;
                    string? id = GetString(root, "id");
                    string? name = GetString(root, "thread_name");
                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                        titles[id] = name;
                }
                catch (JsonException)
                {
                    // 忽略损坏行
                }
            }

            lock (_cacheGate)
            {
                _indexLength = length;
                _indexMtimeTicks = mtimeTicks;
                _indexTitles = titles;
            }
            return titles;
        }
        catch (IOException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (UnauthorizedAccessException)
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void RemoveFromIndex(string sessionId)
    {
        try
        {
            if (!File.Exists(_indexFile))
                return;
            string[] lines = File.ReadAllLines(_indexFile, Encoding.UTF8);
            var kept = new List<string>(lines.Length);
            bool changed = false;
            foreach (string line in lines)
            {
                bool remove = false;
                if (!string.IsNullOrWhiteSpace(line))
                {
                    try
                    {
                        using JsonDocument document = JsonDocument.Parse(line);
                        if (document.RootElement.ValueKind == JsonValueKind.Object
                            && string.Equals(GetString(document.RootElement, "id"), sessionId, StringComparison.OrdinalIgnoreCase))
                        {
                            remove = true;
                        }
                    }
                    catch (JsonException)
                    {
                        // 保留无法解析的行
                    }
                }
                if (remove) changed = true;
                else kept.Add(line);
            }
            if (!changed)
                return;

            string tmp = _indexFile + ".termwork.tmp";
            string content = kept.Count == 0 ? "" : string.Join(Environment.NewLine, kept) + Environment.NewLine;
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            File.Move(tmp, _indexFile, overwrite: true);
            lock (_cacheGate)
            {
                _indexLength = -1;
                _indexMtimeTicks = -1;
            }
        }
        catch
        {
            // 索引清理失败不影响主文件删除
        }
    }

    private bool IsUnderRoot(string fullPath)
    {
        string root = Path.GetFullPath(_sessionsRoot);
        string prefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;
        try
        {
            return Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return null;
        }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        string? a = NormalizePath(left);
        string? b = NormalizePath(right);
        return a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static string CleanText(string? raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string text = WhitespacePattern.Replace(raw, " ").Trim();
        if (text.Length > maxLength)
            text = text[..maxLength] + "…";
        return text;
    }

    private static string? GetString(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value))
            return null;
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null,
        };
    }
}
