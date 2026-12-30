using SigxorWorkbench.Core.Git.Models;

namespace SigxorWorkbench.Core.Git.Services;

/// <summary>解析 git status --porcelain=v2 --branch -z 的输出。</summary>
public static class GitStatusParser
{
    public static GitStatus Parse(string raw)
    {
        var status = new GitStatus { IsRepo = true };
        if (string.IsNullOrEmpty(raw))
            return status;

        string[] tokens = raw.Split('\0');
        for (int i = 0; i < tokens.Length; i++)
        {
            string token = tokens[i];
            if (token.Length == 0)
                continue;

            if (token.StartsWith("# ", StringComparison.Ordinal))
            {
                ParseHeader(status, token);
                continue;
            }

            char type = token[0];
            if (type == '1' && token.Length > 2 && token[1] == ' ')
            {
                string[] parts = token.Split(' ', 9);
                if (parts.Length < 9)
                    continue;
                string xy = parts[1];
                status.Files.Add(MakeChange(xy, parts[8], null));
            }
            else if (type == '2' && token.Length > 2 && token[1] == ' ')
            {
                string[] parts = token.Split(' ', 10);
                if (parts.Length < 10)
                    continue;
                string xy = parts[1];
                string path = parts[9];
                string? origPath = i + 1 < tokens.Length ? tokens[++i] : null;
                status.Files.Add(MakeChange(xy, path, origPath));
            }
            else if (type == 'u' && token.Length > 2 && token[1] == ' ')
            {
                string[] parts = token.Split(' ', 11);
                if (parts.Length < 11)
                    continue;
                status.Files.Add(new GitFileChange
                {
                    Path = parts[10],
                    Index = "U",
                    Worktree = "U",
                    Conflicted = true,
                    Unstaged = true,
                });
            }
            else if (type == '?' && token.Length > 2 && token[1] == ' ')
            {
                status.Files.Add(new GitFileChange
                {
                    Path = token[2..],
                    Untracked = true,
                });
            }
            else if (type == '!' && token.Length > 2 && token[1] == ' ')
            {
                status.IgnoredPaths.Add(token[2..].TrimEnd('/'));
            }
        }
        return status;
    }

    private static void ParseHeader(GitStatus status, string line)
    {
        string body = line[2..];
        int space = body.IndexOf(' ');
        if (space <= 0)
            return;
        string key = body[..space];
        string value = body[(space + 1)..].Trim();
        switch (key)
        {
            case "branch.oid":
                status.Oid = value;
                status.HasHead = value != "(initial)" && !value.All(c => c == '0');
                break;
            case "branch.head":
                if (value == "(detached)")
                {
                    status.Detached = true;
                    status.Branch = "HEAD (detached)";
                }
                else
                {
                    status.Branch = value;
                }
                break;
            case "branch.upstream":
                status.Upstream = value;
                break;
            case "branch.ab":
            {
                foreach (string part in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (part.StartsWith('+') && int.TryParse(part[1..], out int ahead))
                        status.Ahead = ahead;
                    else if (part.StartsWith('-') && int.TryParse(part[1..], out int behind))
                        status.Behind = behind;
                }
                break;
            }
        }
    }

    private static GitFileChange MakeChange(string xy, string path, string? origPath)
    {
        char x = xy.Length > 0 ? xy[0] : '.';
        char y = xy.Length > 1 ? xy[1] : '.';
        return new GitFileChange
        {
            Path = path,
            OrigPath = origPath,
            Index = x.ToString(),
            Worktree = y.ToString(),
            Staged = x != '.',
            Unstaged = y != '.',
        };
    }
}
