using SigxorWorkbench.Core.Services;

namespace SigxorWorkbench.Tests;

public class ExternalLauncherTests
{
    [Fact]
    public void ResolveTarget_KeepsHttpUrl()
    {
        Assert.Equal("https://example.com/a?b=1", ExternalLauncher.ResolveTarget("https://example.com/a?b=1"));
    }

    [Fact]
    public void ResolveTarget_ConvertsFileUri()
    {
        string path = ExternalLauncher.ResolveTarget("file:///C:/Program%20Files/readme.txt");
        Assert.Equal(@"C:\Program Files\readme.txt", path);
    }

    [Fact]
    public void ResolveTarget_KeepsWindowsDrivePath()
    {
        Assert.Equal(@"D:\Home\demo", ExternalLauncher.ResolveTarget(@"D:\Home\demo"));
    }

    [Fact]
    public void ResolveTarget_KeepsUncPath()
    {
        Assert.Equal(@"\\server\share\file.txt", ExternalLauncher.ResolveTarget(@"\\server\share\file.txt"));
    }

    [Fact]
    public void ResolveTarget_StripsLineSuffixForExistingFile()
    {
        using var tmp = new TempDir();
        string file = Path.Combine(tmp.Path, "a.cs");
        File.WriteAllText(file, "x");
        Assert.Equal(file, ExternalLauncher.ResolveTarget(file + ":12:5"));
    }

    [Fact]
    public void ResolveTarget_RejectsUnknownScheme()
    {
        Assert.Throws<InvalidOperationException>(() => ExternalLauncher.ResolveTarget("javascript:alert(1)"));
    }
}
