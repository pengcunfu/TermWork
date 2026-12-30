using SigxorWorkbench.Core.Git.Services;

namespace SigxorWorkbench.Tests;

public class GitStatusParserTests
{
    private const string Sample =
        "# branch.oid 08677cff674fb71975f73a63ca2eb17386d1b993\0" +
        "# branch.head master\0" +
        "# branch.upstream origin/master\0" +
        "# branch.ab +2 -1\0" +
        "1 .M N... 100644 100644 100644 78981922613b2afb6025042ff6bd878ac1994e85 78981922613b2afb6025042ff6bd878ac1994e85 src/中文 文件.cs\0" +
        "1 A. N... 000000 100644 100644 0000000000000000000000000000000000000000 f2ad6c76f0115a6ba5b00456a849810e7ec0af20 staged.txt\0" +
        "2 R. N... 100644 100644 100644 0c3dd90b19be56e9cd94f052f74526aac2458521 0c3dd90b19be56e9cd94f052f74526aac2458521 R100 新名字.txt\0旧名字.txt\0" +
        "u UU N... 100644 100644 100644 100644 aaa bbb ccc conflict.txt\0" +
        "? untracked.txt\0";

    [Fact]
    public void Parse_ReadsBranchHeader()
    {
        var status = GitStatusParser.Parse(Sample);
        Assert.True(status.IsRepo);
        Assert.Equal("master", status.Branch);
        Assert.Equal("origin/master", status.Upstream);
        Assert.False(status.Detached);
        Assert.True(status.HasHead);
        Assert.Equal(2, status.Ahead);
        Assert.Equal(1, status.Behind);
        Assert.Equal("08677cff674fb71975f73a63ca2eb17386d1b993", status.Oid);
    }

    [Fact]
    public void Parse_ReadsAllFileKinds()
    {
        var status = GitStatusParser.Parse(Sample);
        Assert.Equal(5, status.Files.Count);

        var modified = status.Files[0];
        Assert.Equal("src/中文 文件.cs", modified.Path);
        Assert.False(modified.Staged);
        Assert.True(modified.Unstaged);
        Assert.Equal("M", modified.Worktree);

        var staged = status.Files[1];
        Assert.Equal("staged.txt", staged.Path);
        Assert.True(staged.Staged);
        Assert.False(staged.Unstaged);

        var renamed = status.Files[2];
        Assert.Equal("新名字.txt", renamed.Path);
        Assert.Equal("旧名字.txt", renamed.OrigPath);
        Assert.True(renamed.Staged);

        var conflict = status.Files[3];
        Assert.True(conflict.Conflicted);
        Assert.Equal("conflict.txt", conflict.Path);

        var untracked = status.Files[4];
        Assert.True(untracked.Untracked);
        Assert.Equal("untracked.txt", untracked.Path);
    }

    [Fact]
    public void Parse_InitialAndDetached()
    {
        var initial = GitStatusParser.Parse("# branch.oid (initial)\0# branch.head main\0");
        Assert.False(initial.HasHead);
        Assert.Equal("main", initial.Branch);
        Assert.Null(initial.Upstream);

        var detached = GitStatusParser.Parse("# branch.oid abc\0# branch.head (detached)\0");
        Assert.True(detached.Detached);
        Assert.True(detached.HasHead);
    }

    [Fact]
    public void Parse_IgnoredPaths()
    {
        var status = GitStatusParser.Parse("? keep.txt\0! foo.log\0! ignored_dir/\0! dist/assets\0");
        Assert.Single(status.Files);
        Assert.Equal(["foo.log", "ignored_dir", "dist/assets"], status.IgnoredPaths);
    }

    [Fact]
    public void Parse_EmptyIsEmptyRepo()
    {
        var status = GitStatusParser.Parse("");
        Assert.Empty(status.Files);
    }
}
