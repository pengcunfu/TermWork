using SigxorWorkbench.Core.Git.Services;

namespace SigxorWorkbench.Tests;

public class GitLogParserTests
{
    [Fact]
    public void Parse_LogRecords()
    {
        string raw = "aaa\u001f张三\u001fz@x.com\u001f2026-12-15T16:09:37+08:00\u001f修复：中文路径\u001e\n" +
                     "bbb\u001f李四\u001fl@x.com\u001f2026-12-14T10:00:00+08:00\u001finit\u001e\n";
        var commits = GitLogParser.Parse(raw);
        Assert.Equal(2, commits.Count);
        Assert.Equal("aaa", commits[0].Sha);
        Assert.Equal("张三", commits[0].Author);
        Assert.Equal("修复：中文路径", commits[0].Subject);
        Assert.Equal("bbb", commits[1].Sha);
    }

    [Fact]
    public void Parse_NameStatus_HandlesRenameAndSpaces()
    {
        string raw = "A\0a b.txt\0M\0中文.md\0R100\0old name.txt\0new name.txt\0D\0gone.txt\0";
        var files = GitLogParser.ParseNameStatus(raw);
        Assert.Equal(4, files.Count);
        Assert.Equal("A", files[0].Status);
        Assert.Equal("a b.txt", files[0].Path);
        Assert.Equal("M", files[1].Status);
        Assert.Equal("中文.md", files[1].Path);
        Assert.Equal("R100", files[2].Status);
        Assert.Equal("old name.txt", files[2].OrigPath);
        Assert.Equal("new name.txt", files[2].Path);
        Assert.Equal("D", files[3].Status);
        Assert.Equal("gone.txt", files[3].Path);
    }

    [Fact]
    public void Parse_NameStatus_TrimsLeadingNewline()
    {
        string raw = "\nA\0x.txt\0";
        var files = GitLogParser.ParseNameStatus(raw);
        Assert.Single(files);
        Assert.Equal("A", files[0].Status);
        Assert.Equal("x.txt", files[0].Path);
    }

    [Fact]
    public void Parse_Branches()
    {
        string raw = "master\0*\0abc1234\0init\02026-01-01T00:00:00+08:00\nfeature/x\0 \0def5678\0feat\0\n";
        var branches = GitLogParser.ParseBranches(raw);
        Assert.Equal(2, branches.Count);
        Assert.True(branches[0].Current);
        Assert.Equal("master", branches[0].Name);
        Assert.False(branches[1].Current);
        Assert.Equal("feature/x", branches[1].Name);
    }

    [Fact]
    public void Parse_Branches_TrackAheadBehindAndGone()
    {
        string raw = "main\0*\0aaa\0init\0\0origin/main\0ahead 2, behind 1\ndev\0 \0bbb\0dev\0\0origin/dev\0gone\n";
        var branches = GitLogParser.ParseBranches(raw);
        Assert.Equal(2, branches.Count);
        Assert.Equal(2, branches[0].Ahead);
        Assert.Equal(1, branches[0].Behind);
        Assert.False(branches[0].UpstreamGone);
        Assert.True(branches[1].UpstreamGone);
        Assert.Equal(0, branches[1].Ahead);
    }

    [Fact]
    public void Parse_NumStat_NormalBinaryAndRename()
    {
        string raw = "3\t1\tsrc/a.cs\0-\t-\tbin.dat\0 2\t0\t\0old name.txt\0new name.txt\0";
        // 注意：真实输出中重命名前的路径为空字段，这里用取消前导空格后的格式
        raw = "3\t1\tsrc/a.cs\0-\t-\tbin.dat\02\t0\t\0old name.txt\0new name.txt\0";
        var stats = GitLogParser.ParseNumStat(raw);
        Assert.Equal((3, 1), stats["src/a.cs"]);
        Assert.Equal(((int?)null, (int?)null), stats["bin.dat"]);
        Assert.Equal((2, 0), stats["new name.txt"]);
    }
}
