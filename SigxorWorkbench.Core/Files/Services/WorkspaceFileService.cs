using System.Diagnostics;
using SigxorWorkbench.Core.Files.Models;

namespace SigxorWorkbench.Core.Files.Services;

/// <summary>工作空间内的文件浏览、读取、保存与外部打开。所有路径都限制在工作空间根目录内。</summary>
public sealed class WorkspaceFileService
{
    public const int MaxTextBytes = 2 * 1024 * 1024;
    public const int MaxListEntries = 1000;

    /// <summary>
    /// 依赖与构建目录名，仅供文件监听与图标扫描跳过使用；
    /// 文件树列表不再过滤这些目录，所有条目都会原样展示。
    /// </summary>
    public static readonly HashSet<string> IgnoredNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "node_modules", "dist", "build", ".next", ".nuxt", ".venv", "venv",
        "__pycache__", "target", ".idea", ".vs", ".cache", ".turbo", ".parcel-cache",
        "coverage", ".pytest_cache", ".mypy_cache", "bin", "obj",
    };

    /// <summary>把相对路径解析到工作空间内；越界（.. / 绝对路径 / 跨盘符）抛异常。</summary>
    public static string ResolvePath(string root, string relativePath)
    {
        string rootFull = Path.GetFullPath(root)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rel = (relativePath ?? "")
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar)
            .TrimStart(Path.DirectorySeparatorChar);
        if (rel.Contains('\0'))
            throw new InvalidOperationException("非法路径");
        string combined = Path.GetFullPath(Path.Combine(rootFull, rel));
        if (!combined.Equals(rootFull, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("路径超出工作空间范围");
        return combined;
    }

    public static string ToRelative(string root, string fullPath)
    {
        string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string full = Path.GetFullPath(fullPath);
        if (full.Equals(rootFull, StringComparison.OrdinalIgnoreCase))
            return "";
        if (full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return full[(rootFull.Length + 1)..].Replace('\\', '/');
        return full.Replace('\\', '/');
    }

    public DirectoryListing List(string root, string relativePath, bool showHidden = true)
    {
        string dir = ResolvePath(root, relativePath);
        if (!Directory.Exists(dir))
            throw new InvalidOperationException("目录不存在");
        var listing = new DirectoryListing();
        var entries = new List<FileEntry>();

        foreach (string full in Directory.EnumerateFileSystemEntries(dir))
        {
            string name = Path.GetFileName(full);
            bool isDir;
            long size = 0;
            string kind;
            try
            {
                FileAttributes attrs = File.GetAttributes(full);
                isDir = (attrs & FileAttributes.Directory) != 0;
                if (!showHidden && (attrs & FileAttributes.Hidden) != 0)
                    continue;
                if (!isDir)
                {
                    var info = new FileInfo(full);
                    size = info.Length;
                    kind = FileTypeDetector.DetectKind(full);
                }
                else
                {
                    kind = "dir";
                }
            }
            catch
            {
                // 无权限或文件刚被删除时跳过
                continue;
            }

            entries.Add(new FileEntry
            {
                Name = name,
                Path = ToRelative(root, full),
                IsDir = isDir,
                Size = size,
                Kind = kind,
                Ext = isDir ? null : FileTypeDetector.GetExtension(full),
            });
        }

        List<FileEntry> ordered = entries
            .OrderByDescending(e => e.IsDir)
            .ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (ordered.Count > MaxListEntries)
        {
            ordered = ordered.Take(MaxListEntries).ToList();
            listing.Truncated = true;
        }
        listing.Entries = ordered;
        return listing;
    }

    public string CreateFile(string root, string relativePath)
    {
        string rel = NormalizeRelative(relativePath, "文件名不能为空");
        string full = ResolvePath(root, rel);
        if (File.Exists(full) || Directory.Exists(full))
            throw new InvalidOperationException("同名文件或文件夹已存在");
        string? parent = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        File.WriteAllBytes(full, []);
        return ToRelative(root, full);
    }

    public string CreateDirectory(string root, string relativePath)
    {
        string rel = NormalizeRelative(relativePath, "文件夹名不能为空");
        string full = ResolvePath(root, rel);
        if (File.Exists(full) || Directory.Exists(full))
            throw new InvalidOperationException("同名文件或文件夹已存在");
        Directory.CreateDirectory(full);
        return ToRelative(root, full);
    }

    public string Rename(string root, string relativePath, string newName)
    {
        string full = ResolvePath(root, relativePath);
        if (IsRoot(root, full))
            throw new InvalidOperationException("不能重命名工作空间根目录");
        string name = (newName ?? "").Trim();
        ValidateName(name);

        bool isDir = Directory.Exists(full);
        bool isFile = File.Exists(full);
        if (!isDir && !isFile)
            throw new FileNotFoundException("文件或文件夹不存在", relativePath);

        string parent = Path.GetDirectoryName(full)
            ?? throw new InvalidOperationException("无法重命名");
        string newFull = Path.Combine(parent, name);
        if (string.Equals(full, newFull, StringComparison.Ordinal))
            return ToRelative(root, full);
        // 仅大小写不同的重命名在 Windows 上目标路径“已存在”，需要放行
        bool caseOnly = string.Equals(full, newFull, StringComparison.OrdinalIgnoreCase);
        if (!caseOnly && (File.Exists(newFull) || Directory.Exists(newFull)))
            throw new InvalidOperationException("目标名称已存在");

        if (isDir)
            Directory.Move(full, newFull);
        else
            File.Move(full, newFull);
        return ToRelative(root, newFull);
    }

    public void Delete(string root, string relativePath)
    {
        string full = ResolvePath(root, relativePath);
        if (IsRoot(root, full))
            throw new InvalidOperationException("不能删除工作空间根目录");
        if (File.Exists(full))
        {
            ClearReadOnly(full);
            File.Delete(full);
            return;
        }
        if (Directory.Exists(full))
        {
            ClearReadOnlyRecursive(full);
            Directory.Delete(full, recursive: true);
            return;
        }
        throw new FileNotFoundException("文件或文件夹不存在", relativePath);
    }

    public string Copy(string root, string sourceRelativePath, string destRelativePath)
    {
        string src = ResolvePath(root, sourceRelativePath);
        if (IsRoot(root, src))
            throw new InvalidOperationException("不能复制工作空间根目录");
        string dst = ResolvePath(root, destRelativePath);
        if (IsRoot(root, dst))
            throw new InvalidOperationException("目标路径不能是工作空间根目录");
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("源路径与目标路径相同");

        if (File.Exists(src))
        {
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new InvalidOperationException("目标位置已存在同名文件或文件夹");
            string? parent = Path.GetDirectoryName(dst);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);
            File.Copy(src, dst);
            return ToRelative(root, dst);
        }
        if (Directory.Exists(src))
        {
            if (File.Exists(dst) || Directory.Exists(dst))
                throw new InvalidOperationException("目标位置已存在同名文件或文件夹");
            if (dst.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("不能复制到自身或其子目录");
            CopyDirectory(src, dst);
            return ToRelative(root, dst);
        }
        throw new FileNotFoundException("源文件或文件夹不存在", sourceRelativePath);
    }

    public string Move(string root, string sourceRelativePath, string destRelativePath)
    {
        string src = ResolvePath(root, sourceRelativePath);
        if (IsRoot(root, src))
            throw new InvalidOperationException("不能移动工作空间根目录");
        string dst = ResolvePath(root, destRelativePath);
        if (IsRoot(root, dst))
            throw new InvalidOperationException("目标路径不能是工作空间根目录");
        if (string.Equals(src, dst, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("源路径与目标路径相同");

        bool isDir = Directory.Exists(src);
        bool isFile = File.Exists(src);
        if (!isDir && !isFile)
            throw new FileNotFoundException("源文件或文件夹不存在", sourceRelativePath);
        if (isDir && dst.StartsWith(src + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("不能移动到自身或其子目录");
        if (File.Exists(dst) || Directory.Exists(dst))
            throw new InvalidOperationException("目标位置已存在同名文件或文件夹");

        string? parent = Path.GetDirectoryName(dst);
        if (!string.IsNullOrEmpty(parent))
            Directory.CreateDirectory(parent);
        if (isDir)
            Directory.Move(src, dst);
        else
            File.Move(src, dst);
        return ToRelative(root, dst);
    }

    private static string NormalizeRelative(string relativePath, string emptyMessage)
    {
        string rel = (relativePath ?? "").Replace('\\', '/');
        if (rel.Length == 0 || rel.EndsWith('/'))
            throw new InvalidOperationException(emptyMessage);
        int slash = rel.LastIndexOf('/');
        string name = slash >= 0 ? rel[(slash + 1)..] : rel;
        ValidateName(name);
        return rel;
    }

    private static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new InvalidOperationException("名称不能为空");
        if (name is "." or "..")
            throw new InvalidOperationException("名称不合法");
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidOperationException("名称包含非法字符");
        if (name.EndsWith('.') || name.EndsWith(' '))
            throw new InvalidOperationException("名称不能以空格或点结尾");
    }

    private static bool IsRoot(string root, string full)
    {
        string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string fullTrimmed = Path.GetFullPath(full).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(rootFull, fullTrimmed, StringComparison.OrdinalIgnoreCase);
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch
        {
            // 无法修改属性时交给后续删除抛错
        }
    }

    private static void ClearReadOnlyRecursive(string dir)
    {
        ClearReadOnly(dir);
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir))
                ClearReadOnly(file);
            foreach (string sub in Directory.EnumerateDirectories(dir))
            {
                FileAttributes attrs = File.GetAttributes(sub);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    continue;
                ClearReadOnlyRecursive(sub);
            }
        }
        catch
        {
            // 忽略单个条目的属性错误
        }
    }

    private static void CopyDirectory(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string file in Directory.EnumerateFiles(src))
            File.Copy(file, Path.Combine(dst, Path.GetFileName(file)));
        foreach (string dir in Directory.EnumerateDirectories(src))
            CopyDirectory(dir, Path.Combine(dst, Path.GetFileName(dir)));
    }

    public FileReadResult Read(string root, string relativePath)
    {
        string full = ResolvePath(root, relativePath);
        if (!File.Exists(full))
            throw new FileNotFoundException("文件不存在", relativePath);

        var info = new FileInfo(full);
        string kind = FileTypeDetector.DetectKind(full);
        var result = new FileReadResult
        {
            Path = ToRelative(root, full),
            Kind = kind,
            Language = FileTypeDetector.DetectLanguage(full),
            Size = info.Length,
            MtimeMs = MtimeMs(info),
        };

        if (kind is "image" or "pdf" or "audio" or "video")
        {
            // 媒体文件走 files.local 白名单服务，不读内容
            result.IsBinary = true;
            return result;
        }

        byte[] head;
        using (var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            int headLen = (int)Math.Min(fs.Length, 8192);
            head = new byte[headLen];
            int read = fs.ReadAtLeast(head, headLen, throwOnEndOfStream: false);
            if (read < headLen)
                Array.Resize(ref head, read);
        }

        if (kind != "code" && kind != "text" && kind != "markdown" && EncodingService.LooksBinary(head))
        {
            result.Kind = "binary";
            result.IsBinary = true;
            return result;
        }
        if (kind == "code" || kind == "text" || kind == "markdown")
        {
            if (EncodingService.LooksBinary(head))
            {
                result.Kind = "binary";
                result.IsBinary = true;
                return result;
            }
        }

        byte[] data;
        if (info.Length > MaxTextBytes)
        {
            data = new byte[MaxTextBytes];
            using var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int read = fs.ReadAtLeast(data, data.Length, throwOnEndOfStream: false);
            Array.Resize(ref data, read);
            result.Truncated = true;
        }
        else
        {
            data = File.ReadAllBytes(full);
        }

        (string text, string encoding) = EncodingService.Decode(data);
        // 截断可能切在多字节字符中间，去掉尾部替换字符
        if (result.Truncated)
            text = text.TrimEnd('�');

        result.Eol = EncodingService.DetectEol(text);
        // Monaco 不支持单独的 CR 换行，编辑时统一按 LF 展示，保存时按原 eol 写回
        if (result.Eol == "cr")
            text = text.Replace('\r', '\n');

        result.Content = text;
        result.Encoding = encoding;
        return result;
    }

    public FileWriteResult Write(string root, string relativePath, string content, string encoding, string eol, double? expectedMtimeMs)
    {
        string full = ResolvePath(root, relativePath);
        if (!File.Exists(full))
            return new FileWriteResult { Ok = false, Message = "文件不存在或已被删除" };

        var info = new FileInfo(full);
        double currentMtime = MtimeMs(info);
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
        return new FileWriteResult { Ok = true, MtimeMs = MtimeMs(info) };
    }

    public static string MarkdownToHtml(string markdown) => MarkdownRenderer.ToHtml(markdown ?? "");

    public static void RevealInExplorer(string fullPath)
    {
        if (File.Exists(fullPath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = false });
        else if (Directory.Exists(fullPath))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{fullPath}\"") { UseShellExecute = false });
    }

    public static void OpenExternal(string fullPath)
    {
        if (!File.Exists(fullPath) && !Directory.Exists(fullPath))
            throw new FileNotFoundException("文件不存在", fullPath);
        Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
    }

    public static void OpenWithVsCode(string fullPath)
    {
        Process.Start(new ProcessStartInfo("cmd.exe", $"/c code \"{fullPath}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
    }

    private static double MtimeMs(FileInfo info) =>
        new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds();
}
