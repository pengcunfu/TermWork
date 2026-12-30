namespace SigxorWorkbench.Core.Workspaces.Models;

/// <summary>工作空间内扫描到的候选图标文件。</summary>
public sealed record WorkspaceIconCandidate(string Path, string Name);

/// <summary>工作空间图标扫描结果。</summary>
public sealed record WorkspaceIconScanResult(List<WorkspaceIconCandidate> Icons, bool Truncated);
