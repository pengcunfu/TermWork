using System.IO;
using SigxorTermWork.Core;

namespace SigxorTermWork.Tests;

public class AppPathsTests
{
    [Fact]
    public void ImportLegacyData_CopiesUserDataWithoutTouchingLegacyDirectory()
    {
        using var root = new TempDir();
        string legacy = Path.Combine(root.Path, "TermWork");
        string target = Path.Combine(root.Path, "SigxorTermWork");
        Directory.CreateDirectory(Path.Combine(legacy, "icons"));
        Directory.CreateDirectory(Path.Combine(legacy, "claude-skills", "demo"));
        Directory.CreateDirectory(Path.Combine(legacy, "AppData", "terminal-history", "pane-1"));
        File.WriteAllText(Path.Combine(legacy, "workspaces.json"), "[{\"id\":\"w1\"}]");
        File.WriteAllText(Path.Combine(legacy, "session.json"), "{\"tabs\":[]}");
        File.WriteAllText(Path.Combine(legacy, "window.json"), "{\"width\":1200}");
        File.WriteAllBytes(Path.Combine(legacy, "icons", "a.png"), [1, 2, 3]);
        File.WriteAllText(Path.Combine(legacy, "claude-skills", "demo", "SKILL.md"), "skill");
        File.WriteAllText(Path.Combine(legacy, "AppData", "terminal-history", "pane-1", "powershell_history.txt"), "ls");

        Assert.True(AppPaths.ImportLegacyData(legacy, target));

        Assert.Equal("[{\"id\":\"w1\"}]", File.ReadAllText(Path.Combine(target, "workspaces.json")));
        Assert.Equal("{\"tabs\":[]}", File.ReadAllText(Path.Combine(target, "session.json")));
        Assert.Equal("{\"width\":1200}", File.ReadAllText(Path.Combine(target, "window.json")));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(target, "icons", "a.png")));
        Assert.Equal("skill", File.ReadAllText(Path.Combine(target, "claude-skills", "demo", "SKILL.md")));
        Assert.Equal("ls", File.ReadAllText(Path.Combine(target, "AppData", "terminal-history", "pane-1", "powershell_history.txt")));

        // 旧目录保持原样
        Assert.True(File.Exists(Path.Combine(legacy, "workspaces.json")));
        Assert.True(File.Exists(Path.Combine(legacy, "icons", "a.png")));
    }

    [Fact]
    public void ImportLegacyData_IsIdempotentAndDoesNotOverwriteExistingFiles()
    {
        using var root = new TempDir();
        string legacy = Path.Combine(root.Path, "TermWork");
        string target = Path.Combine(root.Path, "SigxorTermWork");
        Directory.CreateDirectory(legacy);
        File.WriteAllText(Path.Combine(legacy, "workspaces.json"), "legacy");

        Assert.True(AppPaths.ImportLegacyData(legacy, target));
        File.WriteAllText(Path.Combine(target, "workspaces.json"), "current");
        File.WriteAllText(Path.Combine(legacy, "workspaces.json"), "legacy-changed");

        Assert.False(AppPaths.ImportLegacyData(legacy, target));
        Assert.Equal("current", File.ReadAllText(Path.Combine(target, "workspaces.json")));
    }

    [Fact]
    public void ImportLegacyData_MissingLegacyDirectoryReturnsFalse()
    {
        using var root = new TempDir();
        string legacy = Path.Combine(root.Path, "missing");
        string target = Path.Combine(root.Path, "SigxorTermWork");

        Assert.False(AppPaths.ImportLegacyData(legacy, target));
        Assert.False(Directory.Exists(target));
    }
}
