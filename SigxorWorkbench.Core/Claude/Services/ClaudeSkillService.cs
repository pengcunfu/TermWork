using System.Text;
using SigxorWorkbench.Core.Claude.Models;
using SigxorWorkbench.Core.Files.Models;
using SigxorWorkbench.Core.Files.Services;

namespace SigxorWorkbench.Core.Claude.Services;

/// <summary>
/// 扫描 Claude Code 技能（用户级 ~/.claude/skills 与工作空间 .claude/skills），读取技能文件内容；
/// 并把用户级技能目录实时镜像备份到 SigxorWorkbench 数据目录（claude-skills），
/// 源目录变化（含文件修改、新增、删除、重命名）后防抖对账，保持两边一致。
/// </summary>
public sealed class ClaudeSkillService : IDisposable
{
    public const int MaxReadBytes = 1024 * 1024;
    private const int MaxSkillFiles = 500;
    private const int DebounceMilliseconds = 400;
    private const int WatchRetryMilliseconds = 2000;

    private static readonly EnumerationOptions RecursiveFiles = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        MatchCasing = MatchCasing.CaseInsensitive,
    };

    private readonly string _claudeConfigDir;
    private readonly string _backupDirectory;
    private readonly bool _enableWatcher;
    private readonly object _gate = new();
    private readonly object _syncGate = new();

    private FileSystemWatcher? _watcher;
    private Timer? _timer;
    private bool _disposed;
    private bool _syncing;
    private string? _lastSyncedAt;
    private string? _lastError;

    /// <summary>实时监听触发同步并产生文件变化时发出（携带本次同步时间）。</summary>
    public event Action<string?>? Changed;

    public ClaudeSkillService(string? claudeConfigDir = null, string? backupDirectory = null, bool enableWatcher = true)
    {
        _claudeConfigDir = string.IsNullOrWhiteSpace(claudeConfigDir)
            ? DefaultClaudeConfigDirectory()
            : Path.GetFullPath(claudeConfigDir);
        _backupDirectory = string.IsNullOrWhiteSpace(backupDirectory)
            ? Path.Combine(AppPaths.UserDataDirectory, "claude-skills")
            : Path.GetFullPath(backupDirectory);
        _enableWatcher = enableWatcher;

        if (_enableWatcher)
        {
            lock (_gate)
                EnsureTimerAndWatcherLocked();
        }

        // 启动时先做一次全量对账，把离线期间的变化补进备份
        if (Directory.Exists(UserSkillsDirectory))
            SyncNow();
    }

    /// <summary>Claude Code 配置目录（遵循 CLAUDE_CONFIG_DIR，默认 ~/.claude）。</summary>
    public static string DefaultClaudeConfigDirectory()
    {
        string? configured = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim());
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".claude");
    }

    public string UserSkillsDirectory => Path.Combine(_claudeConfigDir, "skills");

    public string BackupDirectory => _backupDirectory;

    /// <summary>列出用户级技能，以及指定工作空间下的项目级技能。</summary>
    public List<ClaudeSkillInfo> List(string? workspacePath = null)
    {
        var result = new List<ClaudeSkillInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        ScanSkillsRoot(UserSkillsDirectory, "user", seen, result);
        if (!string.IsNullOrWhiteSpace(workspacePath))
        {
            string projectRoot;
            try
            {
                projectRoot = Path.Combine(Path.GetFullPath(workspacePath), ".claude", "skills");
            }
            catch
            {
                return result;
            }
            ScanSkillsRoot(projectRoot, "project", seen, result);
        }
        return result;
    }

    private static void ScanSkillsRoot(
        string root,
        string source,
        HashSet<string> seen,
        List<ClaudeSkillInfo> output)
    {
        if (!Directory.Exists(root))
            return;

        List<string> directories;
        try
        {
            directories = Directory.EnumerateDirectories(root)
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return;
        }

        foreach (string rawDir in directories)
        {
            string dir;
            try
            {
                dir = Path.GetFullPath(rawDir);
            }
            catch
            {
                continue;
            }
            if (!seen.Add(dir))
                continue;

            string dirName = Path.GetFileName(dir);
            if (string.IsNullOrEmpty(dirName) || dirName.StartsWith('.'))
                continue;

            string? skillFile = FindSkillFile(dir);
            if (skillFile is null)
                continue;

            ClaudeSkillInfo? info = BuildSkillInfo(dir, source, dirName, skillFile);
            if (info is not null)
                output.Add(info);
        }
    }

    private static string? FindSkillFile(string skillDirectory)
    {
        string direct = Path.Combine(skillDirectory, "SKILL.md");
        if (File.Exists(direct))
            return direct;
        try
        {
            foreach (string file in Directory.EnumerateFiles(skillDirectory))
            {
                if (string.Equals(Path.GetFileName(file), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                    return file;
            }
        }
        catch
        {
            // ignore
        }
        return null;
    }

    private static ClaudeSkillInfo? BuildSkillInfo(string directory, string source, string dirName, string skillFile)
    {
        var files = new List<ClaudeSkillFileInfo>();
        DateTime updatedUtc = DateTime.MinValue;
        try
        {
            var skillInfo = new FileInfo(skillFile);
            if (skillInfo.Exists)
                updatedUtc = skillInfo.LastWriteTimeUtc;

            foreach (string file in Directory.EnumerateFiles(directory, "*", RecursiveFiles))
            {
                if (files.Count >= MaxSkillFiles)
                    break;
                string rel = WorkspaceFileService.ToRelative(directory, file);
                if (rel.Length == 0 || IsIgnoredSkillPath(rel))
                    continue;
                FileInfo info;
                try
                {
                    info = new FileInfo(file);
                    if (!info.Exists)
                        continue;
                }
                catch
                {
                    continue;
                }
                if (info.LastWriteTimeUtc > updatedUtc)
                    updatedUtc = info.LastWriteTimeUtc;
                files.Add(new ClaudeSkillFileInfo
                {
                    Path = rel,
                    Size = info.Length,
                    IsMarkdown = IsMarkdownPath(rel),
                });
            }
        }
        catch
        {
            // 目录被并发改动时保留已读取到的部分
        }

        files.Sort((a, b) =>
        {
            bool aSkill = IsSkillFile(a.Path);
            bool bSkill = IsSkillFile(b.Path);
            if (aSkill != bSkill)
                return aSkill ? -1 : 1;
            return string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase);
        });

        string text = ReadTextHead(skillFile, 128 * 1024, out _);
        ParseFrontmatter(text, out string? frontmatterName, out string? description, out string? firstBodyLine);

        string name = !string.IsNullOrWhiteSpace(frontmatterName)
            ? frontmatterName.Trim()
            : dirName;

        return new ClaudeSkillInfo
        {
            Id = $"{source}:{dirName}",
            Name = name,
            Description = (description ?? firstBodyLine ?? "").Trim(),
            Source = source,
            DirName = dirName,
            DirectoryPath = directory,
            UpdatedAt = updatedUtc == DateTime.MinValue
                ? ""
                : updatedUtc.ToString("O"),
            Files = files,
        };
    }

    private static bool IsIgnoredSkillPath(string relativePath)
    {
        foreach (string segment in relativePath.Split('/'))
        {
            if (segment.Equals(".git", StringComparison.OrdinalIgnoreCase)
                || segment.Equals("node_modules", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsSkillFile(string relativePath) =>
        relativePath.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase);

    private static bool IsMarkdownPath(string path)
    {
        string ext = Path.GetExtension(path);
        return ext.Equals(".md", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>读取技能目录内的文件；relativePath 为空时默认读取 SKILL.md。</summary>
    public ClaudeSkillContent Read(string? workspacePath, string source, string dirName, string? relativePath = null)
    {
        string skillDirectory = ResolveSkillDirectory(workspacePath, source, dirName);
        string relative = string.IsNullOrWhiteSpace(relativePath) ? "" : relativePath.Trim();
        if (relative.Length == 0)
        {
            string? skillFile = FindSkillFile(skillDirectory);
            if (skillFile is null)
                throw new FileNotFoundException("技能目录中没有 SKILL.md", "SKILL.md");
            relative = WorkspaceFileService.ToRelative(skillDirectory, skillFile);
        }

        string full = WorkspaceFileService.ResolvePath(skillDirectory, relative);
        if (!File.Exists(full))
            throw new FileNotFoundException("技能文件不存在", relative);

        var info = new FileInfo(full);
        string kind = FileTypeDetector.DetectKind(full);
        var result = new ClaudeSkillContent
        {
            Path = WorkspaceFileService.ToRelative(skillDirectory, full),
            Kind = kind,
            Language = FileTypeDetector.DetectLanguage(full),
            IsMarkdown = IsMarkdownPath(full),
            Size = info.Length,
            MtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
        };

        if (kind is "image" or "pdf" or "audio" or "video")
        {
            // 媒体文件走 files.local/skill 白名单服务，不读内容
            result.IsBinary = true;
            return result;
        }

        byte[] head;
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            int headLength = (int)Math.Min(info.Length, 8192);
            head = new byte[headLength];
            int read = headLength > 0 ? stream.ReadAtLeast(head, headLength, throwOnEndOfStream: false) : 0;
            if (read < headLength)
                Array.Resize(ref head, read);
        }

        if (EncodingService.LooksBinary(head))
        {
            result.IsBinary = true;
            result.Kind = "binary";
            return result;
        }

        byte[] data;
        using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (info.Length > MaxReadBytes)
            {
                data = new byte[MaxReadBytes];
                int read = stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
                Array.Resize(ref data, read);
                result.Truncated = true;
            }
            else
            {
                data = new byte[stream.Length];
                int read = data.Length > 0 ? stream.ReadAtLeast(data, data.Length, throwOnEndOfStream: false) : 0;
                if (read < data.Length)
                    Array.Resize(ref data, read);
            }
        }

        (string text, string encoding) = EncodingService.Decode(data);
        if (result.Truncated)
            text = text.TrimEnd('�');
        result.Eol = EncodingService.DetectEol(text);
        if (result.Eol == "cr")
            text = text.Replace('\r', '\n');
        result.Encoding = encoding;
        result.Content = text;
        return result;
    }

    /// <summary>保存技能文件（带上一次的修改时间做冲突检测，与工作空间文件保存语义一致）。</summary>
    public FileWriteResult Write(
        string? workspacePath,
        string source,
        string dirName,
        string relativePath,
        string content,
        string encoding,
        string eol,
        double? expectedMtimeMs)
    {
        string skillDirectory = ResolveSkillDirectory(workspacePath, source, dirName);
        string full = WorkspaceFileService.ResolvePath(skillDirectory, relativePath);
        if (!File.Exists(full))
            return new FileWriteResult { Ok = false, Message = "文件不存在或已被删除" };

        var info = new FileInfo(full);
        double currentMtime = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
        if (expectedMtimeMs.HasValue && Math.Abs(currentMtime - expectedMtimeMs.Value) > 1.0)
        {
            return new FileWriteResult
            {
                Ok = false,
                Conflict = true,
                MtimeMs = currentMtime,
                Message = "文件已被外部修改",
            };
        }

        string normalized = EncodingService.NormalizeEol(content ?? "", eol);
        byte[] bytes = EncodingService.Encode(normalized, encoding);
        AtomicFile.WriteAllBytes(full, bytes);
        info.Refresh();
        return new FileWriteResult
        {
            Ok = true,
            MtimeMs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
        };
    }

    /// <summary>解析技能目录内文件的绝对路径（供 files.local/skill 媒体服务做白名单校验）；越界或不存在时返回 null。</summary>
    public string? ResolveMediaFile(string? workspacePath, string source, string dirName, string? relativePath)
    {
        try
        {
            string skillDirectory = ResolveSkillDirectory(workspacePath, source, dirName);
            string relative = (relativePath ?? "").Trim();
            if (relative.Length == 0)
                return null;
            string full = WorkspaceFileService.ResolvePath(skillDirectory, relative);
            return File.Exists(full) ? full : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>把来源与目录名解析成技能绝对目录，并限制在对应技能根目录内。</summary>
    public string ResolveSkillDirectory(string? workspacePath, string source, string dirName)
    {
        if (string.IsNullOrWhiteSpace(dirName)
            || dirName.Contains('/')
            || dirName.Contains('\\')
            || dirName.Contains('\0')
            || dirName is "." or "..")
        {
            throw new InvalidOperationException("无效的技能目录名");
        }

        string root;
        if (string.Equals(source, "user", StringComparison.OrdinalIgnoreCase))
        {
            root = UserSkillsDirectory;
        }
        else if (string.Equals(source, "project", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(workspacePath))
                throw new InvalidOperationException("缺少工作空间");
            root = Path.Combine(Path.GetFullPath(workspacePath), ".claude", "skills");
        }
        else
        {
            throw new InvalidOperationException("未知的技能来源");
        }

        string full = WorkspaceFileService.ResolvePath(root, dirName);
        if (!Directory.Exists(full))
            throw new DirectoryNotFoundException("技能目录不存在");
        return full;
    }

    // ---------------- 实时备份同步 ----------------

    public ClaudeSkillSyncStatus GetSyncStatus()
    {
        bool sourceExists = Directory.Exists(UserSkillsDirectory);
        bool backupExists = Directory.Exists(_backupDirectory);
        lock (_gate)
        {
            return new ClaudeSkillSyncStatus
            {
                SourceDir = UserSkillsDirectory,
                BackupDir = _backupDirectory,
                SourceExists = sourceExists,
                BackupExists = backupExists,
                Watching = _watcher is not null,
                Syncing = _syncing,
                SyncedAt = _lastSyncedAt,
                FileCount = CountFiles(_backupDirectory),
                LastError = _lastError,
            };
        }
    }

    /// <summary>把 ~/.claude/skills 镜像备份到数据目录；源目录不存在时不删除已有备份。</summary>
    public ClaudeSkillSyncResult SyncNow()
    {
        string source = UserSkillsDirectory;
        if (!Directory.Exists(source))
        {
            return new ClaudeSkillSyncResult
            {
                Ok = false,
                FileCount = CountFiles(_backupDirectory),
                Error = $"未找到 Claude 技能目录：{source}",
            };
        }

        lock (_syncGate)
        {
            lock (_gate)
                _syncing = true;
            try
            {
                Directory.CreateDirectory(_backupDirectory);
                MirrorOutcome outcome = Mirror(source, _backupDirectory);
                string syncedAt = DateTime.Now.ToString("O");
                lock (_gate)
                {
                    _lastSyncedAt = syncedAt;
                    _lastError = outcome.Error;
                }
                return new ClaudeSkillSyncResult
                {
                    Ok = outcome.Error is null,
                    Copied = outcome.Copied,
                    Deleted = outcome.Deleted,
                    FileCount = outcome.FileCount,
                    SyncedAt = syncedAt,
                    Error = outcome.Error,
                };
            }
            catch (Exception ex)
            {
                lock (_gate)
                    _lastError = ex.Message;
                return new ClaudeSkillSyncResult
                {
                    Ok = false,
                    FileCount = CountFiles(_backupDirectory),
                    Error = ex.Message,
                };
            }
            finally
            {
                lock (_gate)
                    _syncing = false;
            }
        }
    }

    /// <summary>用数据目录中的备份覆盖恢复 ~/.claude/skills（显式操作，会同步删除源目录中多余的文件）。</summary>
    public ClaudeSkillSyncResult RestoreFromBackup()
    {
        if (!Directory.Exists(_backupDirectory))
        {
            return new ClaudeSkillSyncResult
            {
                Ok = false,
                Error = "尚未生成技能备份",
            };
        }

        lock (_syncGate)
        {
            lock (_gate)
                _syncing = true;
            try
            {
                Directory.CreateDirectory(UserSkillsDirectory);
                MirrorOutcome outcome = Mirror(_backupDirectory, UserSkillsDirectory);
                string syncedAt = DateTime.Now.ToString("O");
                lock (_gate)
                {
                    _lastSyncedAt = syncedAt;
                    _lastError = outcome.Error;
                }
                ClaudeSkillSyncResult result = new()
                {
                    Ok = outcome.Error is null,
                    Copied = outcome.Copied,
                    Deleted = outcome.Deleted,
                    FileCount = CountFiles(_backupDirectory),
                    SyncedAt = syncedAt,
                    Error = outcome.Error,
                };
                try { Changed?.Invoke(syncedAt); } catch { }
                return result;
            }
            catch (Exception ex)
            {
                lock (_gate)
                    _lastError = ex.Message;
                return new ClaudeSkillSyncResult
                {
                    Ok = false,
                    FileCount = CountFiles(_backupDirectory),
                    Error = ex.Message,
                };
            }
            finally
            {
                lock (_gate)
                    _syncing = false;
            }
        }
    }

    private void EnsureTimerAndWatcherLocked()
    {
        if (_disposed || !_enableWatcher)
            return;

        _timer ??= new Timer(_ => OnTimer(), null, Timeout.Infinite, Timeout.Infinite);

        bool sourceExists = Directory.Exists(UserSkillsDirectory);
        if (sourceExists && _watcher is null)
        {
            try
            {
                var watcher = new FileSystemWatcher(UserSkillsDirectory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName
                        | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.CreationTime,
                    InternalBufferSize = 64 * 1024,
                };
                watcher.Changed += (_, _) => ScheduleSync();
                watcher.Created += (_, _) => ScheduleSync();
                watcher.Deleted += (_, _) => ScheduleSync();
                watcher.Renamed += (_, _) => ScheduleSync();
                watcher.Error += (_, _) => ScheduleSync(800);
                watcher.EnableRaisingEvents = true;
                _watcher = watcher;
            }
            catch
            {
                _watcher = null;
            }
        }
        else if (!sourceExists && _watcher is not null)
        {
            try
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Dispose();
            }
            catch
            {
                // ignore
            }
            _watcher = null;
        }

        // 源目录暂时不存在时低频轮询，等目录出现后自动挂上监听并补做同步
        if (!sourceExists)
            _timer?.Change(WatchRetryMilliseconds, Timeout.Infinite);
    }

    private void ScheduleSync(int delayMilliseconds = DebounceMilliseconds)
    {
        lock (_gate)
        {
            if (_disposed || _timer is null)
                return;
            try { _timer.Change(delayMilliseconds, Timeout.Infinite); } catch { }
        }
    }

    private void OnTimer()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            EnsureTimerAndWatcherLocked();
        }

        if (!Directory.Exists(UserSkillsDirectory))
            return;

        ClaudeSkillSyncResult result = SyncNow();
        if (result.Ok && (result.Copied > 0 || result.Deleted > 0))
        {
            try { Changed?.Invoke(result.SyncedAt); } catch { }
        }
    }

    private sealed class MirrorOutcome
    {
        public int Copied;
        public int Deleted;
        public int FileCount;
        public string? Error;
    }

    private static MirrorOutcome Mirror(string sourceRoot, string targetRoot)
    {
        var outcome = new MirrorOutcome();
        var errors = new List<string>();
        var sourceFiles = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
        var sourceDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (string file in Directory.EnumerateFiles(sourceRoot, "*", RecursiveFiles))
            {
                string rel = WorkspaceFileService.ToRelative(sourceRoot, file);
                if (rel.Length == 0)
                    continue;
                sourceFiles[rel] = new FileInfo(file);
            }
            foreach (string dir in Directory.EnumerateDirectories(sourceRoot, "*", RecursiveFiles))
            {
                string rel = WorkspaceFileService.ToRelative(sourceRoot, dir);
                if (rel.Length > 0)
                    sourceDirs.Add(rel);
            }
        }
        catch (Exception ex)
        {
            outcome.Error = ex.Message;
            return outcome;
        }
        outcome.FileCount = sourceFiles.Count;

        foreach ((string rel, FileInfo sourceInfo) in sourceFiles)
        {
            try
            {
                string target = WorkspaceFileService.ResolvePath(targetRoot, rel);
                var targetInfo = new FileInfo(target);
                bool same = targetInfo.Exists
                    && targetInfo.Length == sourceInfo.Length
                    && Math.Abs((targetInfo.LastWriteTimeUtc - sourceInfo.LastWriteTimeUtc).TotalSeconds) < 2;
                if (same)
                    continue;

                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                if (!TryCopy(sourceInfo.FullName, target))
                {
                    errors.Add(rel);
                    continue;
                }
                outcome.Copied++;
            }
            catch (Exception ex)
            {
                errors.Add($"{rel}: {ex.Message}");
            }
        }

        if (Directory.Exists(targetRoot))
        {
            try
            {
                foreach (string targetFile in Directory.EnumerateFiles(targetRoot, "*", RecursiveFiles))
                {
                    string rel = WorkspaceFileService.ToRelative(targetRoot, targetFile);
                    if (sourceFiles.ContainsKey(rel))
                        continue;
                    try
                    {
                        File.Delete(targetFile);
                        outcome.Deleted++;
                    }
                    catch (Exception ex)
                    {
                        errors.Add($"{rel}: {ex.Message}");
                    }
                }

                List<string> targetDirs;
                try
                {
                    targetDirs = Directory.EnumerateDirectories(targetRoot, "*", RecursiveFiles)
                        .OrderByDescending(d => d.Length)
                        .ToList();
                }
                catch
                {
                    targetDirs = [];
                }
                foreach (string dir in targetDirs)
                {
                    string rel = WorkspaceFileService.ToRelative(targetRoot, dir);
                    if (sourceDirs.Contains(rel))
                        continue;
                    try
                    {
                        if (!Directory.EnumerateFileSystemEntries(dir).Any())
                            Directory.Delete(dir);
                    }
                    catch
                    {
                        // 目录非空或被占用时忽略
                    }
                }
            }
            catch (Exception ex)
            {
                errors.Add(ex.Message);
            }
        }

        if (errors.Count > 0)
        {
            string head = string.Join("; ", errors.Take(3));
            outcome.Error = errors.Count > 3 ? $"{head} 等 {errors.Count} 项失败" : head;
        }
        return outcome;
    }

    private static bool TryCopy(string source, string target)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                File.Copy(source, target, overwrite: true);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (DirectoryNotFoundException)
            {
                return false;
            }
            catch (IOException)
            {
                Thread.Sleep(80);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(80);
            }
        }
        return false;
    }

    private static int CountFiles(string root)
    {
        if (!Directory.Exists(root))
            return 0;
        try
        {
            return Directory.EnumerateFiles(root, "*", RecursiveFiles).Count();
        }
        catch
        {
            return 0;
        }
    }

    // ---------------- Frontmatter 解析 ----------------

    private static string ReadTextHead(string path, int maxBytes, out bool truncated)
    {
        truncated = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            int length = (int)Math.Min(stream.Length, maxBytes);
            byte[] data = new byte[length];
            int read = length > 0 ? stream.ReadAtLeast(data, length, throwOnEndOfStream: false) : 0;
            if (read < length)
                Array.Resize(ref data, read);
            truncated = stream.Length > maxBytes;
            (string text, _) = EncodingService.Decode(data);
            return text;
        }
        catch
        {
            return "";
        }
    }

    /// <summary>解析 SKILL.md 的 frontmatter（name / description，支持块标量）以及正文首行作为兜底说明。</summary>
    internal static void ParseFrontmatter(
        string text,
        out string? name,
        out string? description,
        out string? firstBodyLine)
    {
        name = null;
        description = null;
        firstBodyLine = null;
        string? parsedName = null;
        string? parsedDescription = null;
        if (string.IsNullOrEmpty(text))
            return;

        using var reader = new StringReader(text);
        string? first = reader.ReadLine();
        if (first is null)
            return;

        if (first.Trim() != "---")
        {
            firstBodyLine = BodyLineFrom(first);
            if (firstBodyLine is null)
            {
                while (reader.ReadLine() is { } bodyLine)
                {
                    firstBodyLine = BodyLineFrom(bodyLine);
                    if (firstBodyLine is not null)
                        break;
                }
            }
            return;
        }

        string? blockKey = null;
        bool blockFolded = false;
        bool inBlock = false;
        var blockLines = new List<string>();

        void ApplyValue(string key, string value)
        {
            if (key == "name" && parsedName is null && value.Length > 0)
                parsedName = value;
            else if (key == "description" && parsedDescription is null && value.Length > 0)
                parsedDescription = value;
        }

        void FlushBlock()
        {
            if (!inBlock)
                return;
            string value = blockFolded
                ? string.Join(' ', blockLines.Where(l => l.Length > 0))
                : string.Join('\n', blockLines).Trim();
            if (blockKey is not null)
                ApplyValue(blockKey, value.Trim());
            inBlock = false;
            blockKey = null;
            blockLines.Clear();
        }

        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Trim() == "---")
            {
                FlushBlock();
                break;
            }

            if (inBlock)
            {
                if (line.Length == 0 || char.IsWhiteSpace(line[0]))
                {
                    blockLines.Add(line.Trim());
                    continue;
                }
                FlushBlock();
            }

            if (line.Length == 0 || char.IsWhiteSpace(line[0]))
                continue;

            int colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            string key = line[..colon].Trim();
            string value = line[(colon + 1)..].Trim();

            if (value is "|" or ">" or "|-" or ">-" or "|+" or ">+")
            {
                inBlock = true;
                blockKey = key;
                blockFolded = value.StartsWith('>');
                blockLines.Clear();
                continue;
            }

            ApplyValue(key, Unquote(value));
        }
        FlushBlock();

        name = parsedName;
        description = parsedDescription;

        while (reader.ReadLine() is { } trailing)
        {
            firstBodyLine = BodyLineFrom(trailing);
            if (firstBodyLine is not null)
                break;
        }
    }

    private static string? BodyLineFrom(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.Length == 0 || trimmed.StartsWith("---") || trimmed.StartsWith("```"))
            return null;
        string text = trimmed.TrimStart('#').Trim();
        if (text.Length == 0)
            return null;
        return text.Length > 200 ? text[..200] + "…" : text;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2)
        {
            char first = value[0];
            char last = value[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
                return value[1..^1];
        }
        return value;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            try { _timer?.Dispose(); } catch { }
            _timer = null;
            if (_watcher is not null)
            {
                try
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Dispose();
                }
                catch
                {
                    // ignore
                }
                _watcher = null;
            }
        }
    }
}
