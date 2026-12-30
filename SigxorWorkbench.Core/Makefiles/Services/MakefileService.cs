using System.Text;
using System.Text.RegularExpressions;
using SigxorWorkbench.Core.Makefiles.Models;

namespace SigxorWorkbench.Core.Makefiles.Services;

/// <summary>
/// 识别工作空间根目录 Makefile 中的目标与说明，供前端展示并执行 `make &lt;target&gt;`。
/// 只做静态解析，不调用 make，也不执行任何目标。
/// </summary>
public sealed class MakefileService
{
    private static readonly string[] CandidateNames = ["Makefile", "makefile", "GNUmakefile"];

    // 目标行：行首无空白，冒号后不能紧跟等号（排除 := 赋值）
    private static readonly Regex TargetLine = new(
        @"^([A-Za-z0-9_][A-Za-z0-9_.-]*(?:[ \t]+[A-Za-z0-9_][A-Za-z0-9_.-]*)*)[ \t]*:(?!=)",
        RegexOptions.Compiled);

    private static readonly Regex EchoLine = new(@"^\s*@?echo\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // help 里的 `make xxx    说明`（目标名后至少两个空白才视为说明）
    private static readonly Regex HelpDesc = new(
        @"\bmake[ \t]+([A-Za-z0-9_.-]+)[ \t]{2,}([^""']+?)[ \t]*""?[ \t]*$",
        RegexOptions.Compiled);

    private static readonly Regex DefaultGoal = new(
        @"^\s*\.DEFAULT_GOAL\s*(?::=|=)\s*([A-Za-z0-9_.-]+)",
        RegexOptions.Compiled);

    private static readonly Regex InlineDesc = new(@"##[ \t]*(.+?)[ \t]*$", RegexOptions.Compiled);

    private static readonly Regex SeparatorLine = new(@"^[=\-*#]+$", RegexOptions.Compiled);

    public MakefileInfo List(string workspacePath)
    {
        string? file = FindMakefile(workspacePath);
        if (file is null)
            return new MakefileInfo { Exists = false, File = null, Targets = [] };

        return new MakefileInfo
        {
            Exists = true,
            File = Path.GetFileName(file),
            Targets = ParseFile(file),
        };
    }

    /// <summary>在工作空间根目录按 GNU Make 的默认查找顺序定位 Makefile。</summary>
    public static string? FindMakefile(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath) || !Directory.Exists(workspacePath))
            return null;
        foreach (string name in CandidateNames)
        {
            string path = Path.Combine(workspacePath, name);
            if (File.Exists(path))
                return path;
        }
        return null;
    }

    /// <summary>解析指定 Makefile 文件中的目标列表，按文件中出现顺序返回。</summary>
    public static List<MakefileTargetInfo> ParseFile(string path)
    {
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch (IOException)
        {
            return [];
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
        return ParseLines(lines);
    }

    /// <summary>解析 Makefile 文本行中的目标列表。</summary>
    public static List<MakefileTargetInfo> ParseLines(IReadOnlyList<string> lines)
    {
        var order = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var helpDesc = new Dictionary<string, string>(StringComparer.Ordinal);
        var inlineDesc = new Dictionary<string, string>(StringComparer.Ordinal);
        var commentDesc = new Dictionary<string, string>(StringComparer.Ordinal);
        string? defaultGoal = null;
        string? firstTarget = null;

        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i];

            Match goalMatch = DefaultGoal.Match(line);
            if (goalMatch.Success)
            {
                defaultGoal ??= goalMatch.Groups[1].Value;
                continue;
            }

            if (EchoLine.IsMatch(line))
            {
                Match helpMatch = HelpDesc.Match(line);
                if (helpMatch.Success)
                {
                    string name = helpMatch.Groups[1].Value;
                    string desc = helpMatch.Groups[2].Value.Trim().TrimEnd('"').Trim();
                    if (desc.Length > 0 && !helpDesc.ContainsKey(name))
                        helpDesc[name] = desc;
                }
                continue;
            }

            Match targetMatch = TargetLine.Match(line);
            if (!targetMatch.Success)
                continue;

            string comment = ReadCommentBlock(lines, i);
            string inline = ReadInlineDesc(line, targetMatch.Length);

            foreach (string name in targetMatch.Groups[1].Value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (name.Length == 0 || name.Contains('%') || name.Contains('$') || name.StartsWith('.'))
                    continue;
                if (seen.Add(name))
                    order.Add(name);
                if (comment.Length > 0 && !commentDesc.ContainsKey(name))
                    commentDesc[name] = comment;
                if (inline.Length > 0 && !inlineDesc.ContainsKey(name))
                    inlineDesc[name] = inline;
                if (firstTarget is null)
                    firstTarget = name;
            }
        }

        string? effectiveDefault = defaultGoal ?? firstTarget;
        var result = new List<MakefileTargetInfo>(order.Count);
        foreach (string name in order)
        {
            string? desc = null;
            if (helpDesc.TryGetValue(name, out string? help) && help.Length > 0)
                desc = help;
            else if (inlineDesc.TryGetValue(name, out string? inline) && inline.Length > 0)
                desc = inline;
            else if (commentDesc.TryGetValue(name, out string? comment) && comment.Length > 0)
                desc = comment;

            result.Add(new MakefileTargetInfo
            {
                Name = name,
                Description = desc,
                IsDefault = string.Equals(name, effectiveDefault, StringComparison.Ordinal),
            });
        }
        return result;
    }

    private static string ReadCommentBlock(IReadOnlyList<string> lines, int targetIndex)
    {
        var block = new List<string>();
        for (int j = targetIndex - 1; j >= 0; j--)
        {
            string line = lines[j];
            if (!line.TrimStart().StartsWith('#'))
                break;
            string text = Regex.Replace(line, @"^\s*#\s?", "").Trim();
            if (text.Length > 0 && !SeparatorLine.IsMatch(text))
                block.Insert(0, text);
        }
        return string.Join(' ', block).Trim();
    }

    private static string ReadInlineDesc(string line, int searchFrom)
    {
        if (searchFrom >= line.Length)
            return "";
        Match match = InlineDesc.Match(line, searchFrom);
        return match.Success ? match.Groups[1].Value.Trim() : "";
    }
}
