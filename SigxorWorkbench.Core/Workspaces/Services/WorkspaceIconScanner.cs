using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using SigxorWorkbench.Core.Files.Services;
using SigxorWorkbench.Core.Workspaces.Models;

namespace SigxorWorkbench.Core.Workspaces.Services;

/// <summary>
/// 在工作空间目录内扫描可用作图标的图片文件（png / jpg / jpeg / ico / svg）。
/// 跳过依赖与构建目录（node_modules、.git、dist、build 等），避免在大型仓库里做无谓遍历。
/// </summary>
public static class WorkspaceIconScanner
{
    public const int DefaultMaxResults = 200;
    public const int DefaultMaxDepth = 6;

    private static readonly HashSet<string> SkippedDirectories = new(
        WorkspaceFileService.IgnoredNames.Concat(new[]
        {
            ".svn", ".hg", "bower_components", "vendor", "out", "release",
            ".svelte-kit", ".parcel-cache", ".gradle", ".angular", ".astro",
            ".turbo", ".vercel", ".output", "DerivedData", "Pods",
        }),
        StringComparer.OrdinalIgnoreCase);

    private static readonly HashSet<string> AllowedExtensions = new(
        WorkspaceIcon.AllowedImageExtensions,
        StringComparer.OrdinalIgnoreCase);

    public static WorkspaceIconScanResult Scan(
        string root,
        int maxResults = DefaultMaxResults,
        int maxDepth = DefaultMaxDepth)
    {
        var icons = new List<WorkspaceIconCandidate>();
        bool truncated = false;
        if (string.IsNullOrWhiteSpace(root))
            return new WorkspaceIconScanResult(icons, false);

        string rootFull;
        try
        {
            rootFull = Path.GetFullPath(root)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch
        {
            return new WorkspaceIconScanResult(icons, false);
        }
        if (!Directory.Exists(rootFull) || maxResults <= 0)
            return new WorkspaceIconScanResult(icons, false);

        var pending = new Queue<(string Dir, int Depth)>();
        pending.Enqueue((rootFull, 0));

        while (pending.Count > 0)
        {
            (string dir, int depth) = pending.Dequeue();
            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir);
            }
            catch
            {
                continue;
            }

            foreach (string file in files)
            {
                string ext = Path.GetExtension(file);
                if (!AllowedExtensions.Contains(ext))
                    continue;
                long length;
                try
                {
                    length = new FileInfo(file).Length;
                }
                catch
                {
                    continue;
                }
                if (length <= 0 || length > WorkspaceIcon.MaxImageBytes)
                    continue;
                if (!IsSquareImage(file, ext))
                    continue;
                if (icons.Count >= maxResults)
                {
                    truncated = true;
                    return new WorkspaceIconScanResult(icons, truncated);
                }
                icons.Add(new WorkspaceIconCandidate(
                    WorkspaceFileService.ToRelative(rootFull, file),
                    Path.GetFileName(file)));
            }

            if (depth >= maxDepth)
                continue;

            IEnumerable<string> subDirs;
            try
            {
                subDirs = Directory.EnumerateDirectories(dir);
            }
            catch
            {
                continue;
            }
            foreach (string sub in subDirs)
            {
                string name = Path.GetFileName(sub);
                if (name.StartsWith('.') || SkippedDirectories.Contains(name))
                    continue;
                try
                {
                    FileAttributes attrs = File.GetAttributes(sub);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch
                {
                    continue;
                }
                pending.Enqueue((sub, depth + 1));
            }
        }

        // 广度优先遍历天然按层级排列，同层再按路径排序，仓库根部的图标优先展示
        icons.Sort((a, b) =>
        {
            int depthCompare = DepthOf(a.Path).CompareTo(DepthOf(b.Path));
            return depthCompare != 0
                ? depthCompare
                : StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path);
        });
        return new WorkspaceIconScanResult(icons, truncated);
    }

    private static int DepthOf(string relativePath)
    {
        int depth = 0;
        foreach (char c in relativePath)
        {
            if (c == '/' || c == '\\')
                depth++;
        }
        return depth;
    }

    // ---------------- 方形校验 ----------------

    private static readonly Regex SvgWidthRegex = new(
        @"\bwidth\s*=\s*[""']\s*([0-9]+(?:\.[0-9]+)?)\s*(?:px)?\s*[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SvgHeightRegex = new(
        @"\bheight\s*=\s*[""']\s*([0-9]+(?:\.[0-9]+)?)\s*(?:px)?\s*[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex SvgViewBoxRegex = new(
        @"\bviewBox\s*=\s*[""']\s*([^""']+)\s*[""']",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>判断图片是否为正方形：宽高相等（SVG 允许 1% 内的浮点误差）。无法识别尺寸时视为不合格。</summary>
    private static bool IsSquareImage(string path, string ext)
    {
        try
        {
            return ext.ToLowerInvariant() switch
            {
                ".png" => IsSquarePng(path),
                ".jpg" or ".jpeg" => IsSquareJpeg(path),
                ".ico" => IsSquareIco(path),
                ".svg" => IsSquareSvg(path),
                _ => false,
            };
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSquarePng(string path)
    {
        byte[] header = new byte[24];
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (ReadFully(stream, header) < header.Length)
            return false;
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!header.AsSpan(0, 8).SequenceEqual(signature))
            return false;
        // IHDR 块：长度(4) + "IHDR"(4) + 宽(4) + 高(4)
        if (header[12] != (byte)'I' || header[13] != (byte)'H' || header[14] != (byte)'D' || header[15] != (byte)'R')
            return false;
        uint width = ReadUInt32BigEndian(header, 16);
        uint height = ReadUInt32BigEndian(header, 20);
        return width > 0 && width == height;
    }

    private static bool IsSquareIco(string path)
    {
        byte[] header = new byte[22];
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (ReadFully(stream, header) < header.Length)
            return false;
        // ICONDIR：reserved(2)=0，type(2)=1，count(2)
        if (header[0] != 0 || header[1] != 0 || header[2] != 1 || header[3] != 0)
            return false;
        // ICONDIRENTRY：width(1)，height(1)，0 表示 256
        int width = header[6] == 0 ? 256 : header[6];
        int height = header[7] == 0 ? 256 : header[7];
        return width == height;
    }

    private static bool IsSquareJpeg(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (stream.ReadByte() != 0xFF || stream.ReadByte() != 0xD8)
            return false;
        while (true)
        {
            int b = stream.ReadByte();
            if (b < 0)
                return false;
            if (b != 0xFF)
                continue;
            int marker = stream.ReadByte();
            while (marker == 0xFF)
                marker = stream.ReadByte();
            if (marker < 0 || marker == 0xD9 || marker == 0xDA)
                return false;
            if (marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                continue;
            byte[] lengthBytes = new byte[2];
            if (ReadFully(stream, lengthBytes) < 2)
                return false;
            int segmentLength = (lengthBytes[0] << 8) | lengthBytes[1];
            if (segmentLength < 2)
                return false;
            bool isSof = marker >= 0xC0 && marker <= 0xCF
                && marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
            if (isSof)
            {
                byte[] sof = new byte[5];
                if (ReadFully(stream, sof) < sof.Length)
                    return false;
                // 精度(1)，高(2)，宽(2)
                int height = (sof[1] << 8) | sof[2];
                int width = (sof[3] << 8) | sof[4];
                return width > 0 && width == height;
            }
            long target = stream.Position + segmentLength - 2;
            if (stream.Seek(target, SeekOrigin.Begin) != target)
                return false;
        }
    }

    private static bool IsSquareSvg(string path)
    {
        byte[] buffer = new byte[8192];
        int read;
        using (FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            read = ReadFully(stream, buffer);
        if (read <= 0)
            return false;
        string text = Encoding.UTF8.GetString(buffer, 0, read);
        int start = text.IndexOf("<svg", StringComparison.OrdinalIgnoreCase);
        if (start < 0)
            return false;
        int end = text.IndexOf('>', start);
        string tag = end > start ? text[start..end] : text[start..];

        Match widthMatch = SvgWidthRegex.Match(tag);
        Match heightMatch = SvgHeightRegex.Match(tag);
        if (widthMatch.Success && heightMatch.Success
            && TryParsePositive(widthMatch.Groups[1].Value, out double width)
            && TryParsePositive(heightMatch.Groups[1].Value, out double height))
        {
            return IsNearlyEqual(width, height);
        }

        Match viewBoxMatch = SvgViewBoxRegex.Match(tag);
        if (viewBoxMatch.Success)
        {
            string[] parts = viewBoxMatch.Groups[1].Value
                .Split([' ', '\t', '\r', '\n', ','], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4
                && TryParsePositive(parts[2], out double vbWidth)
                && TryParsePositive(parts[3], out double vbHeight))
            {
                return IsNearlyEqual(vbWidth, vbHeight);
            }
        }
        return false;
    }

    private static bool TryParsePositive(string text, out double value)
    {
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private static bool IsNearlyEqual(double a, double b)
    {
        double max = Math.Max(a, b);
        return max > 0 && Math.Abs(a - b) <= max * 0.01;
    }

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        int total = 0;
        while (total < buffer.Length)
        {
            int n = stream.Read(buffer, total, buffer.Length - total);
            if (n <= 0)
                break;
            total += n;
        }
        return total;
    }

    private static uint ReadUInt32BigEndian(byte[] buffer, int offset)
    {
        return ((uint)buffer[offset] << 24)
            | ((uint)buffer[offset + 1] << 16)
            | ((uint)buffer[offset + 2] << 8)
            | buffer[offset + 3];
    }
}
