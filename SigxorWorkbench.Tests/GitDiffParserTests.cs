using SigxorWorkbench.Core.Git.Services;

namespace SigxorWorkbench.Tests;

public class GitDiffParserTests
{
    private const string TwoHunks =
        "diff --git a/a.txt b/a.txt\n" +
        "index 1111111..2222222 100644\n" +
        "--- a/a.txt\n" +
        "+++ b/a.txt\n" +
        "@@ -1,4 +1,5 @@\n" +
        " line1\n" +
        "-old2\n" +
        "+new2\n" +
        "+new3\n" +
        " line4\n" +
        "@@ -10,2 +11,1 @@\n" +
        " keep\n" +
        "-gone\n";

    [Fact]
    public void Parse_ReadsHeaderAndHunks()
    {
        ParsedGitDiff diff = GitDiffParser.Parse(TwoHunks);
        Assert.StartsWith("diff --git a/a.txt b/a.txt\n", diff.Header);
        Assert.Contains("--- a/a.txt\n+++ b/a.txt\n", diff.Header);
        Assert.Equal(2, diff.Hunks.Count);

        var first = diff.Hunks[0].Info;
        Assert.Equal("@@ -1,4 +1,5 @@", first.Header);
        Assert.Equal(1, first.OldStart);
        Assert.Equal(4, first.OldLines);
        Assert.Equal(1, first.NewStart);
        Assert.Equal(5, first.NewLines);
        Assert.Equal(5, first.Lines.Count);

        Assert.Equal("context", first.Lines[0].Kind);
        Assert.Equal(1, first.Lines[0].OldLine);
        Assert.Equal(1, first.Lines[0].NewLine);
        Assert.Equal("line1", first.Lines[0].Text);

        Assert.Equal("del", first.Lines[1].Kind);
        Assert.Equal(2, first.Lines[1].OldLine);
        Assert.Null(first.Lines[1].NewLine);
        Assert.Equal("old2", first.Lines[1].Text);

        Assert.Equal("add", first.Lines[2].Kind);
        Assert.Null(first.Lines[2].OldLine);
        Assert.Equal(2, first.Lines[2].NewLine);
        Assert.Equal("new2", first.Lines[2].Text);

        Assert.Equal("add", first.Lines[3].Kind);
        Assert.Equal(3, first.Lines[3].NewLine);

        Assert.Equal("context", first.Lines[4].Kind);
        Assert.Equal(3, first.Lines[4].OldLine);
        Assert.Equal(4, first.Lines[4].NewLine);

        var second = diff.Hunks[1].Info;
        Assert.Equal(10, second.OldStart);
        Assert.Equal(11, second.NewStart);
        Assert.Equal(2, second.Lines.Count);
        Assert.Equal("keep", second.Lines[0].Text);
        Assert.Equal("del", second.Lines[1].Kind);
        Assert.Equal(11, second.Lines[1].OldLine);
    }

    [Fact]
    public void BuildPatch_ContainsOnlySelectedHunk()
    {
        ParsedGitDiff diff = GitDiffParser.Parse(TwoHunks);
        string patch = GitDiffParser.BuildPatch(diff, 1);
        Assert.StartsWith("diff --git a/a.txt b/a.txt\n", patch);
        Assert.Contains("--- a/a.txt\n+++ b/a.txt\n", patch);
        Assert.Contains("@@ -10,2 +11,1 @@\n keep\n-gone\n", patch);
        Assert.DoesNotContain("-old2", patch);
        Assert.DoesNotContain("@@ -1,4 +1,5 @@", patch);
    }

    [Fact]
    public void Parse_PureDeletionHunk()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\n" +
            "--- a/a.txt\n" +
            "+++ b/a.txt\n" +
            "@@ -5,2 +4,0 @@\n" +
            "-x\n" +
            "-y\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        Assert.Single(diff.Hunks);
        var hunk = diff.Hunks[0].Info;
        Assert.Equal(5, hunk.OldStart);
        Assert.Equal(2, hunk.OldLines);
        Assert.Equal(4, hunk.NewStart);
        Assert.Equal(0, hunk.NewLines);
        Assert.Equal(5, hunk.Lines[0].OldLine);
        Assert.Equal(6, hunk.Lines[1].OldLine);
        Assert.Null(hunk.Lines[1].NewLine);
    }

    [Fact]
    public void Parse_KeepsNoNewlineMarkerInRawPatchOnly()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\n" +
            "--- a/a.txt\n" +
            "+++ b/a.txt\n" +
            "@@ -1 +1 @@\n" +
            "-old\n" +
            "\\ No newline at end of file\n" +
            "+new\n" +
            "\\ No newline at end of file\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        Assert.Single(diff.Hunks);
        Assert.Equal(2, diff.Hunks[0].Info.Lines.Count);
        Assert.Equal("old", diff.Hunks[0].Info.Lines[0].Text);
        Assert.Equal("new", diff.Hunks[0].Info.Lines[1].Text);
        string patch = GitDiffParser.BuildPatch(diff, 0);
        Assert.Contains("\\ No newline at end of file\n", patch);
    }

    [Fact]
    public void Parse_EmptyOrBinaryReturnsNoHunks()
    {
        Assert.Empty(GitDiffParser.Parse("").Hunks);
        const string binary =
            "diff --git a/a.bin b/a.bin\n" +
            "index 111..222 100644\n" +
            "Binary files a/a.bin and b/a.bin differ\n";
        ParsedGitDiff diff = GitDiffParser.Parse(binary);
        Assert.Empty(diff.Hunks);
    }

    [Fact]
    public void Parse_IgnoresSecondFileInSameOutput()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\n" +
            "--- a/a.txt\n" +
            "+++ b/a.txt\n" +
            "@@ -1 +1 @@\n" +
            "-a\n" +
            "+b\n" +
            "diff --git a/c.txt b/c.txt\n" +
            "--- a/c.txt\n" +
            "+++ b/c.txt\n" +
            "@@ -1 +1 @@\n" +
            "-c\n" +
            "+d\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        Assert.Single(diff.Hunks);
        Assert.Equal("@@ -1 +1 @@", diff.Hunks[0].Info.Header);
        Assert.DoesNotContain("c.txt", diff.Header);
    }

    [Fact]
    public void Parse_PreservesCrLfInRawPatch()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\r\n" +
            "--- a/a.txt\r\n" +
            "+++ b/a.txt\r\n" +
            "@@ -1 +1 @@\r\n" +
            "-old\r\n" +
            "+new\r\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        Assert.Single(diff.Hunks);
        Assert.Equal("old", diff.Hunks[0].Info.Lines[0].Text);
        Assert.Contains("-old\r\n+new\r\n", diff.Hunks[0].Raw);
        Assert.Contains("@@ -1 +1 @@\r\n", GitDiffParser.BuildPatch(diff, 0));
    }

    [Fact]
    public void BuildSelectionPatch_SelectsPartialBlockLines()
    {
        ParsedGitDiff diff = GitDiffParser.Parse(TwoHunks);
        string? patch = GitDiffParser.BuildSelectionPatch(diff, 0, 0, 2, 2);
        Assert.NotNull(patch);
        Assert.StartsWith("diff --git a/a.txt b/a.txt\n", patch);
        Assert.Contains("@@ -1,3 +1,3 @@\n line1\n-old2\n+new2\n line4\n", patch);
        Assert.DoesNotContain("new3", patch);
        Assert.DoesNotContain("@@ -10,2 +11,1 @@", patch);
    }

    [Fact]
    public void BuildSelectionPatch_PairsReplacementLines()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\n" +
            "--- a/a.txt\n" +
            "+++ b/a.txt\n" +
            "@@ -1,5 +1,5 @@\n" +
            " line1\n" +
            "-line2\n" +
            "-line3\n" +
            "+line2x\n" +
            "+line3x\n" +
            " line5\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        string? patch = GitDiffParser.BuildSelectionPatch(diff, 0, 0, 3, 3);
        Assert.NotNull(patch);
        Assert.Contains("@@ -1,4 +1,4 @@\n line1\n line2\n-line3\n+line3x\n line5\n", patch);
        Assert.DoesNotContain("line2x", patch);
    }

    [Fact]
    public void BuildSelectionPatch_PureAddKeepsOnlySelectedLines()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\n" +
            "--- a/a.txt\n" +
            "+++ b/a.txt\n" +
            "@@ -1,2 +1,5 @@\n" +
            " c1\n" +
            "+a1\n" +
            "+a2\n" +
            "+a3\n" +
            " c2\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        string? patch = GitDiffParser.BuildSelectionPatch(diff, 0, 0, 3, 3);
        Assert.NotNull(patch);
        Assert.Contains("@@ -1,2 +1,3 @@\n c1\n+a2\n c2\n", patch);
        Assert.DoesNotContain("+a1", patch);
        Assert.DoesNotContain("+a3", patch);
    }

    [Fact]
    public void BuildSelectionPatch_PureDeletionSelectsOldLine()
    {
        const string raw =
            "diff --git a/a.txt b/a.txt\n" +
            "--- a/a.txt\n" +
            "+++ b/a.txt\n" +
            "@@ -1,4 +1,3 @@\n" +
            " c1\n" +
            "-gone1\n" +
            "-gone2\n" +
            " c3\n";
        ParsedGitDiff diff = GitDiffParser.Parse(raw);
        string? patch = GitDiffParser.BuildSelectionPatch(diff, 2, 2, 0, 0);
        Assert.NotNull(patch);
        Assert.Contains("@@ -1,4 +1,3 @@\n c1\n-gone1\n gone2\n c3\n", patch);
    }

    [Fact]
    public void BuildSelectionPatch_ReturnsNullWhenNothingSelected()
    {
        ParsedGitDiff diff = GitDiffParser.Parse(TwoHunks);
        Assert.Null(GitDiffParser.BuildSelectionPatch(diff, 0, 0, 0, 0));
        Assert.Null(GitDiffParser.BuildSelectionPatch(diff, 50, 60, 50, 60));
    }

    [Fact]
    public void BuildPatch_OutOfRangeThrows()
    {
        ParsedGitDiff diff = GitDiffParser.Parse(TwoHunks);
        Assert.Throws<ArgumentOutOfRangeException>(() => GitDiffParser.BuildPatch(diff, 5));
        Assert.Throws<ArgumentOutOfRangeException>(() => GitDiffParser.BuildPatch(diff, -1));
    }
}
