namespace SigxorWorkbench.Core;

/// <summary>更新/回滚后由更新器传给新版本进程的启动提示。</summary>
public sealed record StartupNotice(string Kind, string? From, string? To);

/// <summary>
/// 命令行启动参数解析。资源管理器右键菜单「在燧岚工作台打开」以
/// <c>SigxorWorkbench.exe --open "目录路径"</c> 启动宿主；自更新器以
/// <c>SigxorWorkbench.exe --updater apply|rollback ...</c> 启动第二进程。
/// </summary>
public static class StartupArguments
{
    public const string OpenOption = "--open";
    public const string UpdaterOption = "--updater";

    /// <summary>是否为内嵌更新器助手模式（不创建窗口、不初始化 WPF）。</summary>
    public static bool IsUpdaterMode(IReadOnlyList<string>? args) =>
        args is { Count: > 0 } && string.Equals(args[0], UpdaterOption, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析更新器传入的提示参数：
    /// <c>--updated-to X</c>（更新成功）、<c>--rollback-from X --rollback-to Y</c>（看门狗自动回滚）、
    /// <c>--manual-rollback</c>（手动回滚）。
    /// </summary>
    public static StartupNotice? ParseUpdateNotice(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
            return null;

        string? updatedTo = ReadOption(args, "--updated-to");
        if (!string.IsNullOrWhiteSpace(updatedTo))
            return new StartupNotice("updated", null, updatedTo.Trim());

        string? rollbackFrom = ReadOption(args, "--rollback-from");
        string? rollbackTo = ReadOption(args, "--rollback-to");
        if (!string.IsNullOrWhiteSpace(rollbackFrom) || !string.IsNullOrWhiteSpace(rollbackTo))
            return new StartupNotice("rollback", rollbackFrom?.Trim(), rollbackTo?.Trim());

        foreach (string arg in args)
        {
            if (string.Equals(arg, "--manual-rollback", StringComparison.OrdinalIgnoreCase))
                return new StartupNotice("manualRollback", null, null);
        }
        return null;
    }

    private static string? ReadOption(IReadOnlyList<string> args, string option)
    {
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? "";
            if (string.Equals(arg, option, StringComparison.OrdinalIgnoreCase))
                return i + 1 < args.Count ? args[i + 1] : null;
            if (arg.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase))
                return arg[(option.Length + 1)..];
        }
        return null;
    }

    /// <summary>提取要打开的工作空间目录；参数缺失、目录不存在或传入的是文件时回退到所在目录。</summary>
    public static string? ParseOpenPath(IReadOnlyList<string>? args)
    {
        if (args is null || args.Count == 0)
            return null;

        string? raw = null;
        for (int i = 0; i < args.Count; i++)
        {
            string arg = args[i] ?? "";
            if (string.Equals(arg, OpenOption, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 < args.Count)
                    raw = args[i + 1];
                break;
            }
            if (arg.StartsWith(OpenOption + "=", StringComparison.OrdinalIgnoreCase))
            {
                raw = arg[(OpenOption.Length + 1)..];
                break;
            }
        }
        return NormalizeDirectory(raw);
    }

    /// <summary>把路径规范为可登记的工作空间目录：文件取其所在目录，目录必须存在。</summary>
    public static string? NormalizeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        string trimmed = path.Trim().Trim('"').Trim();
        if (trimmed.Length == 0)
            return null;

        try
        {
            string full = Path.GetFullPath(trimmed);
            if (File.Exists(full))
            {
                string? parent = Path.GetDirectoryName(full);
                if (string.IsNullOrEmpty(parent))
                    return null;
                full = parent;
            }
            if (!Directory.Exists(full))
                return null;

            // 盘符 / UNC 根目录（如 C:\）保留末尾分隔符，避免变成指向当前目录的 "C:"。
            string? root = Path.GetPathRoot(full);
            if (!string.IsNullOrEmpty(root) && string.Equals(full, root, StringComparison.OrdinalIgnoreCase))
                return root;
            return full.TrimEnd('\\', '/');
        }
        catch
        {
            return null;
        }
    }
}
