using System.Text.Json.Serialization;

namespace SigxorWorkbench.Core.Workspaces.Models;

/// <summary>工作空间 = 一个项目目录，附带终端默认 shell 与启动命令。</summary>
public sealed class Workspace
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>父工作空间 Id；顶级工作空间为 null。</summary>
    public string? ParentId { get; set; }
    /// <summary>是否为分类：纯分组节点，没有实际工作目录（Path 为空），只用于归拢下级工作空间。</summary>
    public bool IsCategory { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
    public string? ShellId { get; set; }
    public string? StartupCommand { get; set; }
    public int Order { get; set; }
    public string? LastOpenedAt { get; set; }
    /// <summary>是否为存放在数据目录下的临时工作区（由路径推导，不写入配置）。</summary>
    [JsonIgnore]
    public bool Temporary { get; set; }
}
