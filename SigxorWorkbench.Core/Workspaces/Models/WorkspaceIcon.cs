namespace SigxorWorkbench.Core.Workspaces.Models;

/// <summary>
/// 工作空间图标的编码约定：emoji / 短文字原样保存；图片图标保存为 <c>img:文件名</c>，
/// 文件位于图标目录（AppPaths.IconsDirectory 或与 workspaces.json 同级的 icons/）。
/// </summary>
public static class WorkspaceIcon
{
    public const string ImagePrefix = "img:";

    public static readonly string[] AllowedImageExtensions = [".png", ".jpg", ".jpeg", ".ico", ".svg"];

    public const int MaxTextLength = 32;
    public const long MaxImageBytes = 4 * 1024 * 1024;

    public static bool IsImage(string? icon) => GetImageFileName(icon) is not null;

    /// <summary>从 <c>img:文件名</c> 中取出并校验文件名；不是合法图片图标时返回 null。</summary>
    public static string? GetImageFileName(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
            return null;
        string trimmed = icon.Trim();
        if (!trimmed.StartsWith(ImagePrefix, StringComparison.OrdinalIgnoreCase))
            return null;
        string name = trimmed[ImagePrefix.Length..];
        if (string.IsNullOrEmpty(name) || name != Path.GetFileName(name) || name is "." or "..")
            return null;
        if (name.Contains('/') || name.Contains('\\') || name.Contains(':'))
            return null;
        string ext = Path.GetExtension(name).ToLowerInvariant();
        return AllowedImageExtensions.Contains(ext) ? name : null;
    }

    /// <summary>规范化用户输入：空值清除，图片引用校验文件名，普通文字截断长度。</summary>
    public static string? Normalize(string? icon)
    {
        if (string.IsNullOrWhiteSpace(icon))
            return null;
        string trimmed = icon.Trim();
        if (trimmed.StartsWith(ImagePrefix, StringComparison.OrdinalIgnoreCase))
        {
            string? fileName = GetImageFileName(trimmed);
            return fileName is null ? null : ImagePrefix + fileName;
        }
        return trimmed.Length <= MaxTextLength ? trimmed : trimmed[..MaxTextLength];
    }
}
