namespace SigxorWorkbench.Core.Makefiles.Models;

/// <summary>Makefile 中识别出的一个可执行目标。</summary>
public sealed class MakefileTargetInfo
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public bool IsDefault { get; init; }
}

/// <summary>工作空间根目录 Makefile 的识别结果。</summary>
public sealed class MakefileInfo
{
    public bool Exists { get; init; }
    public string? File { get; init; }
    public List<MakefileTargetInfo> Targets { get; init; } = [];
}
