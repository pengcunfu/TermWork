using Markdig;

namespace TermWork.Core.Files.Services;

/// <summary>
/// Markdown → HTML 片段渲染。
/// DisableHtml 转义原始 HTML，预览任意来源文件时不执行内嵌脚本。
/// </summary>
public static class MarkdownRenderer
{
    public const int MaxRenderChars = 2_000_000;

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    public static string ToHtml(string markdown)
    {
        if (markdown.Length > MaxRenderChars)
            throw new InvalidOperationException($"Markdown 超过渲染上限 {MaxRenderChars:N0} 字符，请使用源码模式查看。");
        return Markdig.Markdown.ToHtml(markdown, Pipeline);
    }
}
