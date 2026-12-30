using SigxorWorkbench.Core;
using SigxorWorkbench.Core.Workspaces.Services;

namespace SigxorWorkbench.Tests;

public class StartupArgumentsTests
{
    [Fact]
    public void ParseOpenPath_ReadsDirectoryAfterOpenFlag()
    {
        using var tmp = new TempDir();
        string dir = Path.Combine(tmp.Path, "project");
        Directory.CreateDirectory(dir);

        Assert.Equal(dir, StartupArguments.ParseOpenPath(["--open", dir]));
        Assert.Equal(dir, StartupArguments.ParseOpenPath([$"--open={dir}"]));
        Assert.Equal(dir, StartupArguments.ParseOpenPath(["--unknown", "--open", $"\"{dir}\""]));
        Assert.Equal(dir, StartupArguments.ParseOpenPath(["--open", dir + Path.DirectorySeparatorChar]));
    }

    [Fact]
    public void ParseOpenPath_ReturnsNullForMissingOrInvalidArguments()
    {
        using var tmp = new TempDir();

        Assert.Null(StartupArguments.ParseOpenPath(null));
        Assert.Null(StartupArguments.ParseOpenPath([]));
        Assert.Null(StartupArguments.ParseOpenPath(["--open"]));
        Assert.Null(StartupArguments.ParseOpenPath(["--open", Path.Combine(tmp.Path, "missing")]));
        Assert.Null(StartupArguments.ParseOpenPath(["--other", tmp.Path]));
    }

    [Fact]
    public void ParseOpenPath_FileFallsBackToParentDirectory()
    {
        using var tmp = new TempDir();
        string file = Path.Combine(tmp.Path, "a.txt");
        File.WriteAllText(file, "hi");

        Assert.Equal(tmp.Path, StartupArguments.ParseOpenPath(["--open", file]));
    }

    [Fact]
    public void NormalizeDirectory_PreservesDriveRoot()
    {
        string? root = Path.GetPathRoot(Environment.CurrentDirectory);
        if (string.IsNullOrEmpty(root))
            return;

        Assert.Equal(root, StartupArguments.NormalizeDirectory(root));
    }

    [Fact]
    public void WorkspaceService_FindByPath_FindsNestedWorkspace()
    {
        using var tmp = new TempDir();
        string store = Path.Combine(tmp.Path, "workspaces.json");
        string parentDir = Path.Combine(tmp.Path, "parent");
        string childDir = Path.Combine(tmp.Path, "child");
        Directory.CreateDirectory(parentDir);
        Directory.CreateDirectory(childDir);

        var service = new WorkspaceService(store);
        var parent = service.Add(parentDir);
        var child = service.Add(childDir, null, parent.Id);

        var found = service.FindByPath(childDir + Path.DirectorySeparatorChar);
        Assert.NotNull(found);
        Assert.Equal(child.Id, found!.Id);
        Assert.Null(service.FindByPath(Path.Combine(tmp.Path, "missing")));
    }
}
