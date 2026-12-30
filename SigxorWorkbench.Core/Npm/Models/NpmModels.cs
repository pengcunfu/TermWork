namespace SigxorWorkbench.Core.Npm.Models;

/// <summary>package.json scripts 中识别出的一个脚本。</summary>
public sealed class NpmScriptInfo
{
    public required string Name { get; init; }
    public required string Command { get; init; }
}

/// <summary>工作空间根目录 package.json 的识别结果。</summary>
public sealed class NpmInfo
{
    public bool Exists { get; init; }
    public string? File { get; init; }
    /// <summary>执行脚本使用的包管理器：npm / pnpm / yarn / bun。</summary>
    public string PackageManager { get; init; } = "npm";
    public List<NpmScriptInfo> Scripts { get; init; } = [];
    public string? Error { get; init; }
}
