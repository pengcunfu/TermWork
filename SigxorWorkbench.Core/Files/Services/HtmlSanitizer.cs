using System.Net;
using System.Text;

namespace SigxorWorkbench.Core.Files.Services;

/// <summary>
/// 面向 Markdown 预览的 HTML 白名单清洗器。
/// 允许 README 等文档常见的排版标签（div / img / a / details / table 等），
/// 丢弃脚本、内联样式、事件属性和危险协议，避免预览任意来源文件时执行代码。
/// </summary>
internal static class HtmlSanitizer
{
    private static readonly HashSet<string> AllowedTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "article", "aside", "b", "blockquote", "br", "caption", "center", "code",
        "col", "colgroup", "dd", "del", "details", "div", "dl", "dt", "em", "figcaption", "figure",
        "footer", "h1", "h2", "h3", "h4", "h5", "h6", "header", "hr", "i", "img", "input", "ins",
        "kbd", "li", "main", "mark", "nav", "ol", "p", "pre", "q", "s", "samp", "section", "small",
        "span", "strong", "sub", "summary", "sup", "table", "tbody", "td", "tfoot", "th", "thead",
        "tr", "u", "ul", "var", "wbr",
    };

    /// <summary>这些标签连同其内部内容一起丢弃。</summary>
    private static readonly HashSet<string> DropContentTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "iframe", "object", "embed", "applet", "noscript", "template",
        "svg", "math", "textarea", "title", "xmp", "noembed", "noframes", "plaintext",
        "select", "option", "optgroup", "canvas", "audio", "video", "form", "button",
    };

    private static readonly HashSet<string> VoidTags = new(StringComparer.OrdinalIgnoreCase)
    {
        "br", "col", "hr", "img", "input", "wbr",
    };

    private static readonly HashSet<string> GlobalAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "class", "id", "title", "align", "valign", "width", "height", "dir", "lang",
    };

    private static readonly Dictionary<string, HashSet<string>> TagAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["a"] = new(StringComparer.OrdinalIgnoreCase) { "href", "name" },
        ["img"] = new(StringComparer.OrdinalIgnoreCase) { "src", "alt", "loading" },
        ["table"] = new(StringComparer.OrdinalIgnoreCase) { "border", "cellpadding", "cellspacing" },
        ["td"] = new(StringComparer.OrdinalIgnoreCase) { "colspan", "rowspan" },
        ["th"] = new(StringComparer.OrdinalIgnoreCase) { "colspan", "rowspan" },
        ["ol"] = new(StringComparer.OrdinalIgnoreCase) { "start", "type", "reversed" },
        ["li"] = new(StringComparer.OrdinalIgnoreCase) { "value" },
        ["details"] = new(StringComparer.OrdinalIgnoreCase) { "open" },
        ["input"] = new(StringComparer.OrdinalIgnoreCase) { "type", "checked", "disabled" },
    };

    private static readonly HashSet<string> BooleanAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "checked", "disabled", "open", "reversed",
    };

    private static readonly HashSet<string> NumericAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "width", "height", "colspan", "rowspan", "value", "border", "cellpadding", "cellspacing",
    };

    public static string Sanitize(string html)
    {
        if (string.IsNullOrEmpty(html) || html.IndexOf('<') < 0)
            return html;

        var sb = new StringBuilder(html.Length + 16);
        int i = 0;
        int n = html.Length;

        while (i < n)
        {
            char c = html[i];
            if (c != '<')
            {
                sb.Append(c);
                i++;
                continue;
            }

            if (i + 1 >= n)
            {
                sb.Append("&lt;");
                i++;
                continue;
            }

            char next = html[i + 1];

            // 注释 / doctype / CDATA 等声明一律丢弃
            if (next == '!')
            {
                if (StartsWith(html, i, "<!--"))
                {
                    int end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                }
                else
                {
                    int end = html.IndexOf('>', i + 2);
                    i = end < 0 ? n : end + 1;
                }
                continue;
            }

            // 处理指令（<?xml ...?>）丢弃
            if (next == '?')
            {
                int end = html.IndexOf('>', i + 2);
                i = end < 0 ? n : end + 1;
                continue;
            }

            // 结束标签
            if (next == '/')
            {
                int p = i + 2;
                if (p < n && IsAsciiLetter(html[p]))
                {
                    int nameStart = p;
                    while (p < n && IsTagNameChar(html[p])) p++;
                    string name = html[nameStart..p];
                    int end = html.IndexOf('>', p);
                    if (end < 0)
                    {
                        i = n;
                        continue;
                    }
                    if (AllowedTags.Contains(name) && !VoidTags.Contains(name))
                        sb.Append("</").Append(name.ToLowerInvariant()).Append('>');
                    i = end + 1;
                    continue;
                }
                sb.Append("&lt;");
                i++;
                continue;
            }

            // 开始标签
            if (IsAsciiLetter(next))
            {
                int p = i + 1;
                int nameStart = p;
                while (p < n && IsTagNameChar(html[p])) p++;
                string name = html[nameStart..p];
                string lowerName = name.ToLowerInvariant();

                var attrs = new List<(string Name, string Value)>();
                bool selfClosing = false;
                bool closed = false;

                while (p < n)
                {
                    while (p < n && char.IsWhiteSpace(html[p])) p++;
                    if (p >= n) break;
                    if (html[p] == '>')
                    {
                        p++;
                        closed = true;
                        break;
                    }
                    if (html[p] == '/' && p + 1 < n && html[p + 1] == '>')
                    {
                        selfClosing = true;
                        p += 2;
                        closed = true;
                        break;
                    }
                    if (html[p] == '/')
                    {
                        p++;
                        continue;
                    }

                    int attrStart = p;
                    while (p < n && !char.IsWhiteSpace(html[p]) && html[p] != '=' && html[p] != '>' && html[p] != '/')
                        p++;
                    string attrName = html[attrStart..p];
                    if (attrName.Length == 0)
                    {
                        p++;
                        continue;
                    }

                    while (p < n && char.IsWhiteSpace(html[p])) p++;
                    string value = "";
                    if (p < n && html[p] == '=')
                    {
                        p++;
                        while (p < n && char.IsWhiteSpace(html[p])) p++;
                        if (p < n && (html[p] == '"' || html[p] == '\''))
                        {
                            char quote = html[p++];
                            int valueStart = p;
                            while (p < n && html[p] != quote) p++;
                            value = html[valueStart..p];
                            if (p < n) p++;
                        }
                        else
                        {
                            int valueStart = p;
                            while (p < n && !char.IsWhiteSpace(html[p]) && html[p] != '>') p++;
                            value = html[valueStart..p];
                        }
                    }

                    attrs.Add((attrName, value));
                }

                if (!closed)
                {
                    i = n;
                    continue;
                }
                i = p;

                if (!AllowedTags.Contains(name))
                {
                    if (DropContentTags.Contains(name) && !selfClosing)
                    {
                        int closeStart = FindClosingTag(html, i, name);
                        if (closeStart < 0)
                        {
                            i = n;
                        }
                        else
                        {
                            int closeEnd = html.IndexOf('>', closeStart);
                            i = closeEnd < 0 ? n : closeEnd + 1;
                        }
                    }
                    // 其余未知标签只丢弃标签本身，保留内部文本
                    continue;
                }

                if (lowerName == "input" && !IsCheckboxInput(attrs))
                    continue;

                sb.Append('<').Append(lowerName);
                foreach (var (rawAttrName, rawValue) in attrs)
                {
                    string attrName = rawAttrName.ToLowerInvariant();
                    if (attrName.StartsWith("on", StringComparison.Ordinal))
                        continue;
                    if (!IsAllowedAttribute(lowerName, attrName))
                        continue;

                    string decoded = WebUtility.HtmlDecode(rawValue);
                    if (!IsValidAttributeValue(lowerName, attrName, decoded))
                        continue;

                    if (BooleanAttributes.Contains(attrName))
                    {
                        sb.Append(' ').Append(attrName);
                        continue;
                    }

                    string outputValue = attrName is "href" or "src"
                        ? decoded.Trim()
                        : decoded;
                    sb.Append(' ').Append(attrName).Append("=\"").Append(EscapeAttribute(outputValue)).Append('"');
                }
                sb.Append('>');
                continue;
            }

            // 孤立的 '<' 当作普通文本
            sb.Append("&lt;");
            i++;
        }

        return sb.ToString();
    }

    private static bool IsCheckboxInput(List<(string Name, string Value)> attrs)
    {
        foreach (var (name, value) in attrs)
        {
            if (name.Equals("type", StringComparison.OrdinalIgnoreCase) &&
                WebUtility.HtmlDecode(value).Trim().Equals("checkbox", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsAllowedAttribute(string tag, string attr)
    {
        if (GlobalAttributes.Contains(attr)) return true;
        return TagAttributes.TryGetValue(tag, out var set) && set.Contains(attr);
    }

    private static bool IsValidAttributeValue(string tag, string attr, string value)
    {
        if (attr is "href" or "src")
            return IsSafeUrl(value, allowDataImage: attr == "src");

        if (attr == "type")
        {
            string v = value.Trim();
            if (tag == "input") return v.Equals("checkbox", StringComparison.OrdinalIgnoreCase);
            if (tag == "ol") return v is "1" or "a" or "A" or "i" or "I";
            return false;
        }

        if (attr is "align" or "valign")
        {
            string v = value.Trim().ToLowerInvariant();
            return v is "left" or "right" or "center" or "justify" or "top" or "middle" or "bottom" or "baseline";
        }

        if (attr == "loading")
        {
            string v = value.Trim().ToLowerInvariant();
            return v is "lazy" or "eager";
        }

        if (attr == "dir")
        {
            string v = value.Trim().ToLowerInvariant();
            return v is "ltr" or "rtl" or "auto";
        }

        if (attr == "lang")
            return value.Length <= 32 && value.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');

        if (NumericAttributes.Contains(attr))
            return IsNumericOrPercent(value.Trim(), allowNegative: attr is "value");

        if (attr == "start")
            return IsNumericOrPercent(value.Trim(), allowNegative: true) && !value.Contains('%');

        if (attr is "class" or "id")
            return value.Length <= 256;

        return true;
    }

    private static bool IsNumericOrPercent(string value, bool allowNegative)
    {
        if (value.Length == 0 || value.Length > 16) return false;
        int start = 0;
        if (allowNegative && value[0] == '-') start = 1;
        if (start >= value.Length) return false;
        int end = value.Length;
        if (value[^1] == '%') end--;
        else if (end - start > 2 && value.EndsWith("px", StringComparison.OrdinalIgnoreCase)) end -= 2;
        if (end <= start) return false;
        for (int k = start; k < end; k++)
        {
            if (!char.IsAsciiDigit(value[k])) return false;
        }
        return true;
    }

    private static bool IsSafeUrl(string value, bool allowDataImage)
    {
        string decoded = WebUtility.HtmlDecode(value);
        decoded = decoded
            .Replace("&colon;", ":", StringComparison.OrdinalIgnoreCase)
            .Replace("&tab;", "", StringComparison.OrdinalIgnoreCase)
            .Replace("&newline;", "", StringComparison.OrdinalIgnoreCase);

        // 去掉空白与控制字符后再判断协议，防止 "java\tscript:" 之类的绕过
        var cleaned = new StringBuilder(decoded.Length);
        foreach (char ch in decoded)
        {
            if (!char.IsControl(ch) && !char.IsWhiteSpace(ch))
                cleaned.Append(ch);
        }

        string url = cleaned.ToString();
        if (url.Length == 0) return false;

        int colon = url.IndexOf(':');
        if (colon < 0) return true; // 相对路径

        int slash = url.IndexOfAny(['/', '?', '#']);
        if (slash >= 0 && slash < colon) return true; // 冒号出现在路径/查询里，不是协议

        string scheme = url[..colon].ToLowerInvariant();
        foreach (char ch in scheme)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not '+' and not '-' and not '.')
                return false;
        }

        return scheme switch
        {
            "http" or "https" => true,
            "mailto" or "tel" => true,
            "data" => allowDataImage &&
                      url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) &&
                      !url.StartsWith("data:image/svg", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static int FindClosingTag(string html, int from, string name)
    {
        int i = from;
        while (true)
        {
            int idx = html.IndexOf("</", i, StringComparison.Ordinal);
            if (idx < 0) return -1;
            int p = idx + 2;
            if (p + name.Length <= html.Length &&
                string.Compare(html, p, name, 0, name.Length, StringComparison.OrdinalIgnoreCase) == 0)
            {
                int after = p + name.Length;
                if (after >= html.Length || html[after] == '>' || html[after] == '/' || char.IsWhiteSpace(html[after]))
                    return idx;
            }
            i = idx + 2;
        }
    }

    private static string EscapeAttribute(string value)
    {
        var sb = new StringBuilder(value.Length + 8);
        foreach (char ch in value)
        {
            switch (ch)
            {
                case '&': sb.Append("&amp;"); break;
                case '"': sb.Append("&quot;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                default: sb.Append(ch); break;
            }
        }
        return sb.ToString();
    }

    private static bool StartsWith(string s, int index, string value) =>
        index + value.Length <= s.Length &&
        string.Compare(s, index, value, 0, value.Length, StringComparison.Ordinal) == 0;

    private static bool IsAsciiLetter(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static bool IsTagNameChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or ':';
}
