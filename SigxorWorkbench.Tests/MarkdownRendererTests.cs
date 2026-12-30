using SigxorWorkbench.Core.Files.Services;

namespace SigxorWorkbench.Tests;

public class MarkdownRendererTests
{
    [Fact]
    public void DollarInlineAndDisplayMath_RenderAsKatexDelimiters()
    {
        string html = MarkdownRenderer.ToHtml("前文 $a^2$ 后文\n\n$$\nx = 1\n$$\n");
        Assert.Contains("<span class=\"math\">\\(a^2\\)</span>", html);
        Assert.Contains("<div class=\"math\">", html);
        Assert.Contains("\\[", html);
        Assert.Contains("x = 1", html);
    }

    [Fact]
    public void LatexParenDelimiters_ConvertToInlineMath()
    {
        string html = MarkdownRenderer.ToHtml("矩阵 \\(R \\in \\mathbb{R}^{|U|\\times|I|}\\) 近似");
        Assert.Contains("<span class=\"math\">\\(R \\in \\mathbb{R}^{|U|\\times|I|}\\)</span>", html);
        Assert.DoesNotContain("<p>矩阵 (R", html);
    }

    [Fact]
    public void LatexBracketDelimiters_ConvertToDisplayMath()
    {
        string html = MarkdownRenderer.ToHtml("近似为低秩乘积:\n\\[ R \\approx P Q^\\top,\\quad P\\in\\mathbb{R}^{|U|\\times k} \\]\n预测:");
        Assert.Contains("<div class=\"math\">", html);
        Assert.Contains("R \\approx P Q^\\top", html);
        Assert.Contains("预测:", html);
    }

    [Fact]
    public void MathInsideCode_IsNotTouched()
    {
        string md = "```latex\n\\(a+b\\)\n\\[c+d\\]\n```\n\n行内 `\\(x\\)` 代码\n";
        string html = MarkdownRenderer.ToHtml(md);
        Assert.Contains("class=\"language-latex\">\\(a+b\\)", html);
        Assert.Contains("\\[c+d\\]", html);
        Assert.Contains("<code>\\(x\\)</code>", html);
        Assert.DoesNotContain("class=\"math\"", html);
    }

    [Fact]
    public void RawHtml_LayoutAndImage_AreRendered()
    {
        string md = "<div align=\"center\">\n\n<img src=\"TermLink/Resources/icon.png\" width=\"96\" alt=\"TermLink logo\" />\n\n**标题**\n\n</div>\n";
        string html = MarkdownRenderer.ToHtml(md);
        Assert.Contains("<div align=\"center\">", html);
        Assert.Contains("<img src=\"TermLink/Resources/icon.png\" width=\"96\" alt=\"TermLink logo\">", html);
        Assert.Contains("<strong>标题</strong>", html);
        Assert.Contains("</div>", html);
    }

    [Fact]
    public void RawHtml_ScriptIsRemoved_AndMathStillWorks()
    {
        string html = MarkdownRenderer.ToHtml("<script>alert(1)</script>\n\n$x$");
        Assert.DoesNotContain("<script>", html);
        Assert.DoesNotContain("alert(1)", html);
        Assert.Contains("<span class=\"math\">\\(x\\)</span>", html);
    }

    [Fact]
    public void RawHtml_EventHandlersAndDangerousUrls_AreRemoved()
    {
        string md = "<img src=\"a.png\" onerror=\"alert(1)\">\n\n<a href=\"javascript:alert(1)\">点我</a>\n\n" +
                    "<a href=\"java&colon;script:alert(1)\">实体绕过</a>\n\n" +
                    "<img src=\"data:text/html;base64,PHNjcmlwdD5hbGVydCgxKTwvc2NyaXB0Pg==\">\n\n" +
                    "<div style=\"position:fixed\" onclick=\"alert(1)\">文字</div>\n";
        string html = MarkdownRenderer.ToHtml(md);
        Assert.DoesNotContain("onerror", html);
        Assert.DoesNotContain("onclick", html);
        Assert.DoesNotContain("javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("java&colon;", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("data:text/html", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("style=", html);
        Assert.Contains("<a>点我</a>", html);
        Assert.Contains("<div>文字</div>", html);
    }

    [Fact]
    public void RawHtml_SafeDataImage_IsKept()
    {
        string html = MarkdownRenderer.ToHtml("<img src=\"data:image/png;base64,iVBORw0KGgo=\" alt=\"ok\">");
        Assert.Contains("src=\"data:image/png;base64,iVBORw0KGgo=\"", html);
    }

    [Fact]
    public void TaskListCheckbox_IsKept()
    {
        string html = MarkdownRenderer.ToHtml("- [x] 完成\n- [ ] 未完成\n");
        Assert.Equal(2, html.Split("<input ").Length - 1);
        Assert.Equal(2, html.Split("type=\"checkbox\"").Length - 1);
        Assert.Equal(2, html.Split("disabled").Length - 1);
        Assert.Equal(1, html.Split("checked").Length - 1);
    }
}
