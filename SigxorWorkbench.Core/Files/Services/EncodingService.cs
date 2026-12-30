using System.Text;

namespace SigxorWorkbench.Core.Files.Services;

/// <summary>文本编码检测与编解码（UTF-8 / UTF-8 BOM / UTF-16 / GB18030）。</summary>
public static class EncodingService
{
    static EncodingService()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static readonly string[] SupportedNames = ["utf-8", "utf-8-bom", "utf-16le", "utf-16be", "gb18030"];

    private static readonly UTF8Encoding Utf8Strict = new(false, true);
    private static readonly UnicodeEncoding Utf16Le = new(false, false, true);
    private static readonly UnicodeEncoding Utf16Be = new(true, false, true);
    private static readonly Lazy<Encoding> Gb18030 = new(
        () => Encoding.GetEncoding("GB18030", EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback),
        LazyThreadSafetyMode.ExecutionAndPublication);

    public static (string Text, string Encoding) Decode(byte[] data)
    {
        if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            return (Encoding.UTF8.GetString(data, 3, data.Length - 3), "utf-8-bom");
        if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            return (Encoding.Unicode.GetString(data, 2, data.Length - 2), "utf-16le");
        if (data.Length >= 2 && data[0] == 0xFE && data[1] == 0xFF)
            return (Encoding.BigEndianUnicode.GetString(data, 2, data.Length - 2), "utf-16be");

        if (IsValidUtf8(data))
            return (Encoding.UTF8.GetString(data), "utf-8");

        try
        {
            return (Gb18030.Value.GetString(data), "gb18030");
        }
        catch
        {
            return (Encoding.UTF8.GetString(data), "utf-8");
        }
    }

    public static byte[] Encode(string text, string encodingName)
    {
        switch ((encodingName ?? "utf-8").ToLowerInvariant())
        {
            case "utf-8-bom":
                return [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(text)];
            case "utf-16le":
                return [0xFF, 0xFE, .. Encoding.Unicode.GetBytes(text)];
            case "utf-16be":
                return [0xFE, 0xFF, .. Encoding.BigEndianUnicode.GetBytes(text)];
            case "gb18030":
                return Gb18030.Value.GetBytes(text);
            default:
                return Encoding.UTF8.GetBytes(text);
        }
    }

    public static bool IsValidUtf8(ReadOnlySpan<byte> data)
    {
        try
        {
            Utf8Strict.GetCharCount(data);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    public static string DetectEol(string text)
    {
        int crlf = 0, lf = 0, cr = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    crlf++;
                    i++;
                }
                else
                {
                    cr++;
                }
            }
            else if (text[i] == '\n')
            {
                lf++;
            }
        }
        if (crlf >= lf && crlf >= cr && crlf > 0)
            return "crlf";
        if (cr > lf && cr > 0)
            return "cr";
        return "lf";
    }

    public static string NormalizeEol(string text, string eol)
    {
        string unified = text.Replace("\r\n", "\n").Replace('\r', '\n');
        return eol switch
        {
            "crlf" => unified.Replace("\n", "\r\n"),
            "cr" => unified.Replace("\n", "\r"),
            _ => unified,
        };
    }

    /// <summary>按字节头部启发式判断是否为二进制内容（含 NUL 字节或大量控制字符）。</summary>
    public static bool LooksBinary(byte[] head)
    {
        int sample = Math.Min(head.Length, 8192);
        if (sample == 0)
            return false;
        int suspicious = 0;
        for (int i = 0; i < sample; i++)
        {
            byte b = head[i];
            if (b == 0)
                return true;
            if (b < 0x09 || (b > 0x0D && b < 0x20 && b != 0x1B))
                suspicious++;
        }
        return suspicious > sample / 10;
    }
}
