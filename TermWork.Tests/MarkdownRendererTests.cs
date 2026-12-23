using TermWork.Core.Files.Services;

namespace TermWork.Tests;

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
    public void RawHtml_IsStillEscaped()
    {
        string html = MarkdownRenderer.ToHtml("<script>alert(1)</script> $x$");
        Assert.DoesNotContain("<script>", html);
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("<span class=\"math\">\\(x\\)</span>", html);
    }
}
