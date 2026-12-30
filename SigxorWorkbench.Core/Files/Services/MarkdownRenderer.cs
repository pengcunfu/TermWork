using System.Text;
using Markdig;

namespace SigxorWorkbench.Core.Files.Services;

/// <summary>
/// Markdown → HTML 片段渲染。
/// 允许 README 中常见的原始 HTML（居中 div、img、details 等），
/// 渲染后经 HtmlSanitizer 白名单清洗，脚本、事件属性与危险协议会被移除。
/// 公式交给 Markdig Mathematics 输出 \(...\) / \[...\] 占位，由前端 KaTeX 排版；
/// 除 $...$ / $$...$$ 外，也兼容 LaTeX 常见的 \(...\) / \[...\] 定界符。
/// </summary>
public static class MarkdownRenderer
{
    public const int MaxRenderChars = 2_000_000;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .UseMathematics()
        .Build();

    public static string ToHtml(string markdown)
    {
        if (markdown.Length > MaxRenderChars)
            throw new InvalidOperationException($"Markdown 超过渲染上限 {MaxRenderChars:N0} 字符，请使用源码模式查看。");
        return HtmlSanitizer.Sanitize(Markdig.Markdown.ToHtml(NormalizeMathDelimiters(markdown), Pipeline));
    }

    /// <summary>
    /// 把 \(...\) / \[...\] 归一化为 Markdig Mathematics 能识别的 $...$ / $$...$$。
    /// 围栏代码块与行内代码里的内容原样保留。
    /// </summary>
    private static string NormalizeMathDelimiters(string markdown)
    {
        if (!markdown.Contains("\\(", StringComparison.Ordinal) &&
            !markdown.Contains("\\[", StringComparison.Ordinal))
            return markdown;

        var sb = new StringBuilder(markdown.Length + 64);
        int i = 0;
        int n = markdown.Length;
        bool inFence = false;
        char fenceChar = '\0';
        int fenceLen = 0;

        while (i < n)
        {
            bool atLineStart = i == 0 || markdown[i - 1] == '\n';
            if (atLineStart)
            {
                int lineEnd = FindLineEnd(markdown, i);
                if (inFence)
                {
                    if (TryParseFence(markdown, i, out char closeChar, out int closeLen, out bool restBlank) &&
                        closeChar == fenceChar && closeLen >= fenceLen && restBlank)
                    {
                        inFence = false;
                    }
                    sb.Append(markdown, i, lineEnd - i);
                    i = lineEnd;
                    continue;
                }
                if (TryParseFence(markdown, i, out char openChar, out int openLen, out _))
                {
                    inFence = true;
                    fenceChar = openChar;
                    fenceLen = openLen;
                    sb.Append(markdown, i, lineEnd - i);
                    i = lineEnd;
                    continue;
                }
            }

            char c = markdown[i];
            if (c == '`')
            {
                int run = CountRun(markdown, i, '`');
                int close = FindBacktickRun(markdown, i + run, run);
                if (close >= 0)
                {
                    sb.Append(markdown, i, close + run - i);
                    i = close + run;
                }
                else
                {
                    sb.Append(markdown, i, run);
                    i += run;
                }
                continue;
            }

            if (c == '\\' && i + 1 < n)
            {
                char next = markdown[i + 1];
                if (next == '[')
                {
                    int close = markdown.IndexOf("\\]", i + 2, StringComparison.Ordinal);
                    if (close > i + 2)
                    {
                        string content = markdown.Substring(i + 2, close - i - 2).Trim();
                        if (content.Length > 0)
                        {
                            EnsureBlankLine(sb);
                            sb.Append("$$\n").Append(content).Append("\n$$\n\n");
                            i = close + 2;
                            continue;
                        }
                    }
                }
                else if (next == '(')
                {
                    int close = markdown.IndexOf("\\)", i + 2, StringComparison.Ordinal);
                    if (close > i + 2)
                    {
                        string content = markdown.Substring(i + 2, close - i - 2).Trim();
                        if (content.Length > 0 && !content.Contains("\n\n", StringComparison.Ordinal))
                        {
                            sb.Append('$').Append(content).Append('$');
                            i = close + 2;
                            continue;
                        }
                    }
                }
                else if (next == '\\')
                {
                    sb.Append("\\\\");
                    i += 2;
                    continue;
                }
            }

            sb.Append(c);
            i++;
        }

        return sb.ToString();
    }

    private static void EnsureBlankLine(StringBuilder sb)
    {
        if (sb.Length == 0) return;
        if (sb[^1] == '\n')
        {
            if (sb.Length >= 2 && sb[^2] == '\n') return;
            sb.Append('\n');
        }
        else
        {
            sb.Append("\n\n");
        }
    }

    private static int FindLineEnd(string s, int start)
    {
        int idx = s.IndexOf('\n', start);
        return idx < 0 ? s.Length : idx + 1;
    }

    private static int CountRun(string s, int start, char c)
    {
        int i = start;
        while (i < s.Length && s[i] == c) i++;
        return i - start;
    }

    private static int FindBacktickRun(string s, int start, int runLen)
    {
        int i = start;
        while (i < s.Length)
        {
            if (s[i] != '`') { i++; continue; }
            int len = CountRun(s, i, '`');
            if (len == runLen) return i;
            i += len;
        }
        return -1;
    }

    /// <summary>解析围栏行（``` 或 ~~~，允许最多 3 个前导空格）；restBlank 表示围栏后只有空白。</summary>
    private static bool TryParseFence(string s, int lineStart, out char fenceChar, out int fenceLen, out bool restBlank)
    {
        fenceChar = '\0';
        fenceLen = 0;
        restBlank = false;

        int p = lineStart;
        int spaces = 0;
        while (p < s.Length && s[p] == ' ' && spaces < 4) { p++; spaces++; }
        if (spaces > 3 || p >= s.Length) return false;
        char c = s[p];
        if (c != '`' && c != '~') return false;

        int run = CountRun(s, p, c);
        if (run < 3) return false;

        int lineEnd = FindLineEnd(s, lineStart);
        int end = lineEnd;
        if (end > lineStart && s[end - 1] == '\n') end--;
        if (end > lineStart && s[end - 1] == '\r') end--;

        bool blank = true;
        for (int k = p + run; k < end; k++)
        {
            if (!char.IsWhiteSpace(s[k])) { blank = false; break; }
        }
        // 反引号围栏的 info string 不能再包含反引号，否则不是围栏
        if (c == '`' && !blank && s.IndexOf('`', p + run, end - p - run) >= 0)
            return false;

        fenceChar = c;
        fenceLen = run;
        restBlank = blank;
        return true;
    }
}
