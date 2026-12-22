namespace TermWork.Core;

/// <summary>
/// 命令行启动参数解析。资源管理器右键菜单「在燧岚工作台打开」以
/// <c>TermWork.exe --open "目录路径"</c> 启动宿主。
/// </summary>
public static class StartupArguments
{
    public const string OpenOption = "--open";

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
