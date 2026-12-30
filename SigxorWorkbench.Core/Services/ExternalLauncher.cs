using System.Diagnostics;
using System.Text.RegularExpressions;

namespace SigxorWorkbench.Core.Services;

/// <summary>把终端里的链接、文件路径交给系统浏览器或资源管理器打开。</summary>
public static class ExternalLauncher
{
    private static readonly Regex LineSuffixRegex = new(@":\d+(?::\d+)?$", RegexOptions.Compiled);

    /// <summary>解析点击目标：URL 原样返回，file:// 与本地路径转成本地路径；其余协议拒绝。</summary>
    public static string ResolveTarget(string target)
    {
        string raw = (target ?? "").Trim().Trim('"', '\'');
        if (raw.Length == 0)
            throw new InvalidOperationException("打开目标为空");

        // Windows 盘符路径（C:\... / C:/...）与 UNC 路径（\\server\share）直接按本地路径处理
        bool looksLikeWindowsPath =
            raw.Length >= 3 && char.IsLetter(raw[0]) && raw[1] == ':' && (raw[2] == '\\' || raw[2] == '/');
        if (looksLikeWindowsPath || raw.StartsWith(@"\\", StringComparison.Ordinal))
            return CleanLocalPath(raw);

        if (Uri.TryCreate(raw, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.Scheme))
        {
            string scheme = uri.Scheme.ToLowerInvariant();
            if (scheme is "http" or "https" or "mailto")
                return raw;
            if (scheme == "file")
                return CleanLocalPath(uri.LocalPath);
            if (scheme.Length > 1)
                throw new InvalidOperationException($"不支持的链接协议：{scheme}");
        }

        return CleanLocalPath(raw);
    }

    public static void Open(string target)
    {
        string resolved = ResolveTarget(target);
        if (resolved.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            resolved.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            resolved.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase))
        {
            Process.Start(new ProcessStartInfo(resolved) { UseShellExecute = true });
            return;
        }

        if (Directory.Exists(resolved))
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{resolved}\"") { UseShellExecute = false });
        else if (File.Exists(resolved))
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{resolved}\"") { UseShellExecute = false });
        else
            throw new FileNotFoundException($"路径不存在：{resolved}", resolved);
    }

    private static string CleanLocalPath(string path)
    {
        string expanded = Environment.ExpandEnvironmentVariables(path.Trim());
        if (File.Exists(expanded) || Directory.Exists(expanded))
            return expanded;

        // 去掉编译器 / grep 输出里常见的 :行号(:列号) 后缀
        Match match = LineSuffixRegex.Match(expanded);
        if (match.Success)
        {
            string candidate = expanded[..match.Index];
            if (File.Exists(candidate) || Directory.Exists(candidate))
                return candidate;
        }
        return expanded;
    }
}
