using System.Text;
using System.Text.RegularExpressions;
using SigxorWorkbench.Core.Git.Models;

namespace SigxorWorkbench.Core.Git.Services;

/// <summary>解析后的单个 hunk：展示信息与用于构造补丁的原始文本。</summary>
public sealed class ParsedGitHunk
{
    public GitHunk Info { get; init; } = new();
    public string Raw { get; init; } = "";
    /// <summary>hunk 正文原始行（含前缀与换行符，以及 "\ No newline at end of file" 标记行）。</summary>
    public List<string> RawBodyLines { get; init; } = [];
}

/// <summary>解析后的单文件 unified diff：文件头（diff --git 到第一个 @@ 之前）与 hunks。</summary>
public sealed class ParsedGitDiff
{
    public string Header { get; init; } = "";
    public List<ParsedGitHunk> Hunks { get; init; } = [];
}

/// <summary>
/// 解析 git diff 输出的 unified diff。只处理单文件差异；遇到第二个文件头即停止，
/// 补丁原文按行保留换行符与 CR，确保重新交给 git apply 时字节一致。
/// </summary>
public static partial class GitDiffParser
{
    [GeneratedRegex(@"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@")]
    private static partial Regex HunkHeaderRegex();

    public static ParsedGitDiff Parse(string raw)
    {
        var hunks = new List<ParsedGitHunk>();
        if (string.IsNullOrEmpty(raw))
            return new ParsedGitDiff();

        var header = new StringBuilder();
        var hunkRaw = new StringBuilder();
        var hunkBody = new List<string>();
        GitHunk? current = null;
        int oldLine = 0;
        int newLine = 0;
        bool inHunks = false;
        int fileHeaders = 0;

        foreach (string line in EnumerateLinesWithEnding(raw))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                fileHeaders++;
                if (fileHeaders > 1)
                    break;
            }

            if (line.StartsWith("@@", StringComparison.Ordinal))
            {
                Match match = HunkHeaderRegex().Match(line.TrimEnd('\r', '\n'));
                if (!match.Success)
                    break;
                FlushHunk(hunks, current, hunkRaw, hunkBody);
                inHunks = true;
                current = new GitHunk
                {
                    Header = line.TrimEnd('\r', '\n'),
                    OldStart = int.Parse(match.Groups[1].Value),
                    OldLines = match.Groups[2].Success ? int.Parse(match.Groups[2].Value) : 1,
                    NewStart = int.Parse(match.Groups[3].Value),
                    NewLines = match.Groups[4].Success ? int.Parse(match.Groups[4].Value) : 1,
                };
                oldLine = current.OldStart;
                newLine = current.NewStart;
                hunkRaw.Clear();
                hunkRaw.Append(line);
                hunkBody = [];
                continue;
            }

            if (!inHunks)
            {
                header.Append(line);
                continue;
            }

            if (line.StartsWith("diff --git ", StringComparison.Ordinal) || line.StartsWith("Binary files ", StringComparison.Ordinal))
                break;

            char kind = line[0];
            if (kind != ' ' && kind != '+' && kind != '-' && kind != '\\')
            {
                // 非 hunk 内容行（如 diff 统计信息）结束当前解析
                break;
            }

            hunkRaw.Append(line);
            hunkBody.Add(line);
            if (current is null)
                continue;

            string text = TrimLineEnding(line.AsSpan(1));
            switch (kind)
            {
                case ' ':
                    current.Lines.Add(new GitHunkLine { Kind = "context", OldLine = oldLine++, NewLine = newLine++, Text = text });
                    break;
                case '+':
                    current.Lines.Add(new GitHunkLine { Kind = "add", NewLine = newLine++, Text = text });
                    break;
                case '-':
                    current.Lines.Add(new GitHunkLine { Kind = "del", OldLine = oldLine++, Text = text });
                    break;
                case '\\':
                    // "\ No newline at end of file" 只保留在补丁原文中，不作为展示行
                    break;
            }
        }

        FlushHunk(hunks, current, hunkRaw, hunkBody);
        return new ParsedGitDiff { Header = header.ToString(), Hunks = hunks };
    }

    /// <summary>
    /// 按行号选区构造局部补丁：old 选区对应旧文件（索引区）行号，new 选区对应新文件（工作区）行号。
    /// 某个变更块只要有任一行落在任一选区内就整体纳入；与选中变更块相邻的上下文行一并保留。
    /// 没有选中任何变更时返回 null。
    /// </summary>
    public static string? BuildSelectionPatch(ParsedGitDiff diff, int oldStart, int oldEnd, int newStart, int newEnd)
    {
        bool hasOld = oldStart > 0 && oldEnd >= oldStart;
        bool hasNew = newStart > 0 && newEnd >= newStart;
        if (!hasOld && !hasNew)
            return null;

        var hunksOut = new StringBuilder();
        foreach (ParsedGitHunk hunk in diff.Hunks)
        {
            List<HunkItem> items = BuildItems(hunk);
            if (items.Count == 0)
                continue;

            var selected = new bool[items.Count];
            var keptLines = new List<LineEntry>[items.Count];
            bool any = false;
            for (int i = 0; i < items.Count; i++)
            {
                keptLines[i] = [];
                if (items[i].IsContext)
                    continue;
                List<LineEntry> block = items[i].Lines;
                List<LineEntry> dels = block.Where(e => e.Line.Kind == "del").ToList();
                List<LineEntry> adds = block.Where(e => e.Line.Kind == "add").ToList();
                bool hasDel = dels.Count > 0;
                bool hasAdd = adds.Count > 0;
                bool oldHit = hasOld && dels.Any(e => e.Line.OldLine is int o && o >= oldStart && o <= oldEnd);
                bool newHit = hasNew && adds.Any(e => e.Line.NewLine is int n && n >= newStart && n <= newEnd);
                if (!oldHit && !newHit)
                    continue;

                var keepSet = new HashSet<LineEntry>();
                if (hasDel && hasAdd && dels.Count == adds.Count)
                {
                    // 一一对应的替换行按顺序配对，选中任一侧的某一行只保留该对
                    for (int j = 0; j < dels.Count; j++)
                    {
                        bool hit =
                            (hasOld && dels[j].Line.OldLine is int o && o >= oldStart && o <= oldEnd) ||
                            (hasNew && adds[j].Line.NewLine is int n && n >= newStart && n <= newEnd);
                        if (hit)
                        {
                            keepSet.Add(dels[j]);
                            keepSet.Add(adds[j]);
                        }
                    }
                }
                else
                {
                    foreach (LineEntry entry in block)
                    {
                        bool take = entry.Line.Kind == "del"
                            ? (hasOld && entry.Line.OldLine is int o && o >= oldStart && o <= oldEnd) || (hasAdd && newHit)
                            : (hasNew && entry.Line.NewLine is int n && n >= newStart && n <= newEnd) || (hasDel && oldHit);
                        if (take)
                            keepSet.Add(entry);
                    }
                }
                // 输出顺序：选中删除行 -> 选中新增行 -> 未选中删除行（转为上下文）。
                // 未选中且位于最后一个选中删除行之前的删除行保持原位置作为上下文，
                // 之后的删除行放在新增行之后，保证新旧两侧的行顺序都正确。
                int lastSelectedDel = -1;
                for (int j = 0; j < dels.Count; j++)
                {
                    if (keepSet.Contains(dels[j]))
                        lastSelectedDel = j;
                }
                var deferredContext = new List<LineEntry>();
                for (int j = 0; j < dels.Count; j++)
                {
                    LineEntry entry = dels[j];
                    if (keepSet.Contains(entry))
                    {
                        keptLines[i].Add(entry);
                    }
                    else if (keepSet.Count > 0)
                    {
                        LineEntry contextLine = ToContextLine(entry);
                        if (j < lastSelectedDel)
                            keptLines[i].Add(contextLine);
                        else
                            deferredContext.Add(contextLine);
                    }
                }
                foreach (LineEntry entry in adds)
                {
                    if (keepSet.Contains(entry))
                        keptLines[i].Add(entry);
                }
                keptLines[i].AddRange(deferredContext);
                selected[i] = keptLines[i].Any(e => e.Line.Kind is "del" or "add");
                any |= selected[i];
            }
            if (!any)
                continue;

            var included = new bool[items.Count];
            var filtered = new List<HunkItem>(items.Count);
            for (int i = 0; i < items.Count; i++)
            {
                if (!items[i].IsContext)
                {
                    included[i] = selected[i];
                    filtered.Add(new HunkItem { IsContext = false, Lines = keptLines[i] });
                }
                else
                {
                    filtered.Add(new HunkItem { IsContext = true, Lines = items[i].Lines });
                }
            }
            // 连续的上下文行组成一个上下文段，只要该段紧邻任一选中的变更块就整体保留
            for (int i = 0; i < items.Count;)
            {
                if (!items[i].IsContext)
                {
                    i++;
                    continue;
                }
                int runStart = i;
                while (i < items.Count && items[i].IsContext)
                    i++;
                bool prevSelected = runStart > 0 && selected[runStart - 1];
                bool nextSelected = i < items.Count && selected[i];
                bool keep = prevSelected || nextSelected;
                for (int j = runStart; j < i; j++)
                    included[j] = keep;
            }

            int index = 0;
            while (index < items.Count)
            {
                if (!included[index])
                {
                    index++;
                    continue;
                }
                int runStart = index;
                while (index < items.Count && included[index])
                    index++;
                AppendHunk(hunksOut, filtered, runStart, index - 1);
            }
        }

        if (hunksOut.Length == 0)
            return null;
        return diff.Header + hunksOut;
    }

    private sealed class HunkItem
    {
        public bool IsContext { get; init; }
        public List<LineEntry> Lines { get; init; } = [];
    }

    private sealed class LineEntry
    {
        public GitHunkLine Line { get; init; } = new();
        public string Raw { get; init; } = "";
        public int OldBefore { get; init; }
        public int NewBefore { get; init; }
    }

    private static LineEntry ToContextLine(LineEntry entry) => new()
    {
        // 未选中的删除行仍留在索引区里，作为上下文行保留，才能与后续上下文衔接
        Line = new GitHunkLine { Kind = "context", OldLine = entry.Line.OldLine, Text = entry.Line.Text },
        Raw = " " + entry.Raw[1..],
        OldBefore = entry.OldBefore,
        NewBefore = entry.NewBefore,
    };

    private static List<HunkItem> BuildItems(ParsedGitHunk hunk)
    {
        var raws = new List<string>();
        var markers = new List<string>();
        foreach (string rawLine in hunk.RawBodyLines)
        {
            if (rawLine.StartsWith('\\'))
            {
                if (markers.Count > 0)
                    markers[^1] += rawLine;
            }
            else
            {
                raws.Add(rawLine);
                markers.Add("");
            }
        }

        var items = new List<HunkItem>();
        int oldPos = hunk.Info.OldStart;
        int newPos = hunk.Info.NewStart;
        for (int i = 0; i < hunk.Info.Lines.Count; i++)
        {
            GitHunkLine line = hunk.Info.Lines[i];
            string raw = i < raws.Count
                ? raws[i] + (i < markers.Count ? markers[i] : "")
                : (line.Kind switch { "add" => "+", "del" => "-", _ => " " }) + line.Text + "\n";
            var entry = new LineEntry { Line = line, Raw = raw, OldBefore = oldPos, NewBefore = newPos };

            if (line.Kind == "context")
            {
                items.Add(new HunkItem { IsContext = true, Lines = [entry] });
            }
            else
            {
                if (items.Count == 0 || items[^1].IsContext)
                    items.Add(new HunkItem { IsContext = false });
                items[^1].Lines.Add(entry);
            }

            switch (line.Kind)
            {
                case "context":
                    oldPos++;
                    newPos++;
                    break;
                case "del":
                    oldPos++;
                    break;
                case "add":
                    newPos++;
                    break;
            }
        }
        return items;
    }

    private static void AppendHunk(StringBuilder output, List<HunkItem> items, int start, int end)
    {
        var body = new StringBuilder();
        int oldCount = 0;
        int newCount = 0;
        int firstOldBefore = 0;
        int firstNewBefore = 0;
        bool first = true;
        for (int i = start; i <= end; i++)
        {
            foreach (LineEntry entry in items[i].Lines)
            {
                if (first)
                {
                    firstOldBefore = entry.OldBefore;
                    firstNewBefore = entry.NewBefore;
                    first = false;
                }
                body.Append(entry.Raw);
                if (entry.Line.Kind != "add")
                    oldCount++;
                if (entry.Line.Kind != "del")
                    newCount++;
            }
        }
        if (first)
            return;

        int oldStart = oldCount == 0 ? Math.Max(0, firstOldBefore - 1) : firstOldBefore;
        int newStart = newCount == 0 ? Math.Max(0, firstNewBefore - 1) : firstNewBefore;
        output.Append("@@ -").Append(oldStart).Append(',').Append(oldCount)
            .Append(" +").Append(newStart).Append(',').Append(newCount).Append(" @@\n");
        output.Append(body);
    }

    /// <summary>由文件头与指定 hunk 原文拼出可直接交给 git apply 的补丁。</summary>
    public static string BuildPatch(ParsedGitDiff diff, int hunkIndex)
    {
        if (hunkIndex < 0 || hunkIndex >= diff.Hunks.Count)
            throw new ArgumentOutOfRangeException(nameof(hunkIndex));
        return diff.Header + diff.Hunks[hunkIndex].Raw;
    }

    private static void FlushHunk(List<ParsedGitHunk> hunks, GitHunk? current, StringBuilder hunkRaw, List<string> hunkBody)
    {
        if (current is null)
            return;
        hunks.Add(new ParsedGitHunk { Info = current, Raw = hunkRaw.ToString(), RawBodyLines = [.. hunkBody] });
    }

    private static string TrimLineEnding(ReadOnlySpan<char> text)
    {
        if (text.Length > 0 && text[^1] == '\n')
            text = text[..^1];
        if (text.Length > 0 && text[^1] == '\r')
            text = text[..^1];
        return text.ToString();
    }

    private static IEnumerable<string> EnumerateLinesWithEnding(string raw)
    {
        int start = 0;
        while (start < raw.Length)
        {
            int newline = raw.IndexOf('\n', start);
            if (newline < 0)
            {
                yield return raw[start..];
                yield break;
            }
            yield return raw[start..(newline + 1)];
            start = newline + 1;
        }
    }
}
