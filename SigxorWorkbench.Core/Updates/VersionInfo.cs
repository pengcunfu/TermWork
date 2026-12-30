using System.Diagnostics;
using System.Reflection;

namespace SigxorWorkbench.Core.Updates;

/// <summary>
/// 当前程序版本（单一来源）：优先读可执行文件的产品版本，读不到时回退到入口程序集版本。
/// </summary>
public static class VersionInfo
{
    public static string Current => Resolve();

    private static string Resolve()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe) && File.Exists(exe))
            {
                string? product = FileVersionInfo.GetVersionInfo(exe).ProductVersion;
                if (!string.IsNullOrWhiteSpace(product))
                {
                    // ProductVersion 可能带 "+<commit>" 后缀
                    int plus = product.IndexOf('+');
                    if (plus >= 0)
                        product = product[..plus];
                    product = product.Trim();
                    if (Version.TryParse(product, out _))
                        return product;
                }
            }
        }
        catch
        {
            // 读取文件版本失败时回退到程序集版本
        }

        Version? version = Assembly.GetEntryAssembly()?.GetName().Version
            ?? Assembly.GetExecutingAssembly().GetName().Version;
        return version is null
            ? "0.0.0"
            : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }
}
