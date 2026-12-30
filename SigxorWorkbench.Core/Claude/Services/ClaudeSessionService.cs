using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SigxorWorkbench.Core.Claude.Models;

namespace SigxorWorkbench.Core.Claude.Services;

/// <summary>
/// 读取 / 管理 Claude Code 会话记录（~/.claude/projects/&lt;编码后的项目路径&gt;/*.jsonl）。
/// 与 Claude Code CLI、VS Code 扩展共用同一份会话目录，因此这里能列出在 VS Code 中产生的会话。
/// </summary>
public sealed class ClaudeSessionService
{
    // 只读头部与尾部即可拿到入口、首条输入与 AI 标题，避免整文件扫描大 jsonl
    private const int HeadChars = 256 * 1024;
    private const int TailBytes = 1024 * 1024;
    private const long FullScanThreshold = 1024 * 1024;

    private static readonly Regex SessionIdPattern = new(@"^[A-Za-z0-9_-]{1,128}$", RegexOptions.Compiled);
    private static readonly Regex CommandArgsPattern = new(@"<command-args>([\s\S]*?)</command-args>", RegexOptions.Compiled);
    private static readonly Regex CommandNamePattern = new(@"<command-name>([\s\S]*?)</command-name>", RegexOptions.Compiled);
    private static readonly Regex TagPattern = new(@"<[^>]+>", RegexOptions.Compiled);
    private static readonly Regex WhitespacePattern = new(@"\s+", RegexOptions.Compiled);

    private readonly string _projectsRoot;
    private readonly object _cacheGate = new();
    private readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    private sealed class CacheEntry
    {
        public long Length;
        public long MtimeTicks;
        public ClaudeSessionInfo Info = null!;
    }

    private sealed class ParseState
    {
        public string? SessionId;
        public string? Entrypoint;
        public string? Branch;
        public string? FirstPrompt;
        public string? AiTitle;
        public string? LastPrompt;
        public string? Summary;
    }

    public ClaudeSessionService(string? projectsRoot = null)
    {
        _projectsRoot = projectsRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude",
            "projects");
    }

    /// <summary>
    /// Claude Code 把 cwd 编码成项目目录名：非 ASCII 字母数字的字符都替换为 '-'。
    /// </summary>
    public static string EncodeProjectPath(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var sb = new StringBuilder(full.Length);
        foreach (char c in full)
            sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        return sb.ToString();
    }

    /// <summary>列出某个工作空间下的全部 Claude Code 会话，按最近更新时间倒序。</summary>
    public List<ClaudeSessionInfo> List(string workspacePath)
    {
        string? directory = FindProjectDirectory(workspacePath);
        if (directory is null)
            return [];

        var result = new List<ClaudeSessionInfo>();
        try
        {
            foreach (string file in Directory.EnumerateFiles(directory, "*.jsonl"))
            {
                ClaudeSessionInfo? info = ReadSession(file);
                if (info is not null)
                    result.Add(info);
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

    /// <summary>删除会话记录（jsonl 以及同名的子代理 / 工具结果目录）。</summary>
    public bool Delete(string workspacePath, string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || !SessionIdPattern.IsMatch(sessionId))
            throw new InvalidOperationException("无效的会话 ID");

        string? directory = FindProjectDirectory(workspacePath);
        if (directory is null)
            return false;

        string jsonl = Path.Combine(directory, sessionId + ".jsonl");
        if (!File.Exists(jsonl))
            return false;

        File.Delete(jsonl);

        string subDirectory = Path.Combine(directory, sessionId);
        if (Directory.Exists(subDirectory))
            Directory.Delete(subDirectory, recursive: true);

        lock (_cacheGate)
            _cache.Remove(jsonl);

        return true;
    }

    private string? FindProjectDirectory(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(_projectsRoot))
            return null;
        string encoded = EncodeProjectPath(workspacePath);
        string candidate = Path.Combine(_projectsRoot, encoded);
        if (Directory.Exists(candidate))
            return candidate;

        // 兜底：盘符 / 路径大小写差异导致直接拼接找不到时，按不区分大小写匹配一次
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(_projectsRoot))
            {
                if (string.Equals(Path.GetFileName(dir), encoded, StringComparison.OrdinalIgnoreCase))
                    return dir;
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private ClaudeSessionInfo? ReadSession(string file)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(file);
            if (!info.Exists || info.Length == 0)
                return null;
        }
        catch
        {
            return null;
        }

        long length = info.Length;
        long mtimeTicks = info.LastWriteTimeUtc.Ticks;
        lock (_cacheGate)
        {
            if (_cache.TryGetValue(file, out CacheEntry? cached)
                && cached.Length == length
                && cached.MtimeTicks == mtimeTicks)
            {
                return cached.Info;
            }
        }

        ParseState state = ParseFile(file, length);
        string sessionId = state.SessionId ?? Path.GetFileNameWithoutExtension(file);
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        string prompt = NormalizePrompt(state.FirstPrompt);
        string title = !string.IsNullOrWhiteSpace(state.AiTitle)
            ? state.AiTitle.Trim()
            : !string.IsNullOrWhiteSpace(state.Summary)
                ? CleanPrompt(state.Summary, 100)
                : !string.IsNullOrWhiteSpace(state.FirstPrompt)
                    ? CleanPrompt(state.FirstPrompt, 100)
                    : !string.IsNullOrWhiteSpace(state.LastPrompt)
                        ? CleanPrompt(state.LastPrompt, 100)
                        : "未命名会话";
        if (title.Length > 120)
            title = title[..120] + "…";

        var result = new ClaudeSessionInfo
        {
            SessionId = sessionId,
            Title = title,
            Prompt = string.IsNullOrWhiteSpace(prompt) ? null : prompt,
            Branch = state.Branch,
            Entrypoint = state.Entrypoint,
            UpdatedAt = info.LastWriteTimeUtc.ToString("O"),
            SizeBytes = length,
        };

        lock (_cacheGate)
        {
            _cache[file] = new CacheEntry { Length = length, MtimeTicks = mtimeTicks, Info = result };
        }
        return result;
    }

    private static ParseState ParseFile(string file, long length)
    {
        var state = new ParseState();
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (length <= FullScanThreshold)
            {
                using var reader = new StreamReader(stream, Encoding.UTF8, true, 64 * 1024);
                while (reader.ReadLine() is { } line)
                    ParseLine(line, state);
                return state;
            }

            // 头部：入口类型、cwd、分支、首条用户输入
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 64 * 1024, leaveOpen: true))
            {
                int chars = 0;
                while (chars < HeadChars && reader.ReadLine() is { } line)
                {
                    chars += line.Length + 1;
                    ParseLine(line, state);
                    if (state.FirstPrompt is not null && state.Entrypoint is not null)
                        break;
                }
            }

            // 尾部：AI 标题与最近一条输入（ai-title 通常追加在文件末尾）
            stream.Seek(Math.Max(0, length - TailBytes), SeekOrigin.Begin);
            if (stream.Position > 0)
            {
                int b;
                while ((b = stream.ReadByte()) >= 0 && b != '\n')
                {
                    // 跳过被截断的首行
                }
            }
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 64 * 1024, leaveOpen: false))
            {
                while (reader.ReadLine() is { } line)
                    ParseTailLine(line, state);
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
        return state;
    }

    private static void ParseTailLine(string line, ParseState state)
    {
        if (line.Contains("\"ai-title\"", StringComparison.Ordinal)
            || line.Contains("\"last-prompt\"", StringComparison.Ordinal)
            || line.Contains("\"summary\"", StringComparison.Ordinal)
            || (state.Entrypoint is null && line.Contains("\"entrypoint\"", StringComparison.Ordinal))
            || (state.Branch is null && line.Contains("\"gitBranch\"", StringComparison.Ordinal)))
        {
            ParseLine(line, state);
        }
    }

    private static void ParseLine(string line, ParseState state)
    {
        if (line.Length == 0)
            return;
        // 快速跳过无关行，避免解析超长的 tool / blob 记录
        if (!line.Contains("\"user\"", StringComparison.Ordinal)
            && !line.Contains("\"ai-title\"", StringComparison.Ordinal)
            && !line.Contains("\"last-prompt\"", StringComparison.Ordinal)
            && !line.Contains("\"summary\"", StringComparison.Ordinal)
            && !line.Contains("\"entrypoint\"", StringComparison.Ordinal)
            && !line.Contains("\"gitBranch\"", StringComparison.Ordinal)
            && !line.Contains("\"cwd\"", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            string? type = GetString(root, "type");
            if (type is null)
                return;

            if (state.SessionId is null && GetString(root, "sessionId") is { Length: > 0 } sid)
                state.SessionId = sid;
            if (state.Entrypoint is null && GetString(root, "entrypoint") is { Length: > 0 } entry)
                state.Entrypoint = entry;
            if (state.Branch is null && GetString(root, "gitBranch") is { Length: > 0 } branch)
                state.Branch = branch;

            switch (type)
            {
                case "ai-title":
                    if (GetString(root, "aiTitle") is { Length: > 0 } aiTitle)
                        state.AiTitle = aiTitle;
                    break;
                case "last-prompt":
                    if (GetString(root, "lastPrompt") is { Length: > 0 } lastPrompt)
                        state.LastPrompt = lastPrompt;
                    break;
                case "summary":
                    if (GetString(root, "summary") is { Length: > 0 } summary)
                        state.Summary = summary;
                    break;
                case "user":
                    if (state.FirstPrompt is null)
                        TryReadUserPrompt(root, state);
                    break;
            }
        }
        catch (JsonException)
        {
            // 损坏或截断的行忽略
        }
    }

    private static void TryReadUserPrompt(JsonElement root, ParseState state)
    {
        if (GetBool(root, "isMeta") || GetBool(root, "isSidechain"))
            return;
        if (!root.TryGetProperty("message", out JsonElement message) || message.ValueKind != JsonValueKind.Object)
            return;
        if (!message.TryGetProperty("content", out JsonElement content))
            return;

        string text = ExtractText(content);
        if (string.IsNullOrWhiteSpace(text))
            return;
        string trimmed = text.TrimStart();
        // 跳过本地命令回显、系统提醒等非用户输入
        if (trimmed.StartsWith("<local-command", StringComparison.Ordinal)
            || trimmed.StartsWith("<system-reminder>", StringComparison.Ordinal))
            return;
        state.FirstPrompt = text;
    }

    private static string ExtractText(JsonElement content)
    {
        if (content.ValueKind == JsonValueKind.String)
            return content.GetString() ?? "";
        if (content.ValueKind != JsonValueKind.Array)
            return "";

        var sb = new StringBuilder();
        foreach (JsonElement item in content.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string? type = GetString(item, "type");
            if (type == "text" && GetString(item, "text") is { Length: > 0 } text)
            {
                if (sb.Length > 0)
                    sb.Append('\n');
                sb.Append(text);
            }
        }
        return sb.ToString();
    }

    private static string NormalizePrompt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string cleaned = CleanPrompt(raw, 400);
        return cleaned;
    }

    /// <summary>把提示文本压成单行标题：斜杠命令保留参数，去掉 XML 标签。</summary>
    private static string CleanPrompt(string raw, int maxLength)
    {
        string text = raw.Trim();
        Match nameMatch = CommandNamePattern.Match(text);
        if (nameMatch.Success)
        {
            string name = nameMatch.Groups[1].Value.Trim();
            Match argsMatch = CommandArgsPattern.Match(text);
            string args = argsMatch.Success ? argsMatch.Groups[1].Value.Trim() : "";
            text = string.IsNullOrWhiteSpace(args) ? name : $"{name} {args}";
        }
        text = TagPattern.Replace(text, " ");
        text = WhitespacePattern.Replace(text, " ").Trim();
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

    private static bool GetBool(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.True;
    }
}
