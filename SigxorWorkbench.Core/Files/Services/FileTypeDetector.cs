namespace SigxorWorkbench.Core.Files.Services;

/// <summary>按扩展名/文件头判断文件类型与 Monaco 语言标识。</summary>
public static class FileTypeDetector
{
    private static readonly Dictionary<string, string> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        [".ts"] = "typescript", [".mts"] = "typescript", [".cts"] = "typescript", [".tsx"] = "typescript",
        [".js"] = "javascript", [".mjs"] = "javascript", [".cjs"] = "javascript", [".jsx"] = "javascript",
        [".json"] = "json", [".jsonc"] = "json", [".json5"] = "json",
        [".html"] = "html", [".htm"] = "html", [".vue"] = "html", [".svelte"] = "html",
        [".css"] = "css", [".scss"] = "scss", [".less"] = "less",
        [".md"] = "markdown", [".markdown"] = "markdown",
        [".xml"] = "xml", [".svg"] = "xml", [".csproj"] = "xml", [".props"] = "xml", [".targets"] = "xml",
        [".xaml"] = "xml", [".plist"] = "xml",
        [".yaml"] = "yaml", [".yml"] = "yaml",
        [".cs"] = "csharp", [".c"] = "c", [".h"] = "c", [".cpp"] = "cpp", [".cc"] = "cpp", [".cxx"] = "cpp", [".hpp"] = "cpp",
        [".go"] = "go", [".rs"] = "rust", [".py"] = "python", [".pyw"] = "python",
        [".java"] = "java", [".php"] = "php", [".rb"] = "ruby",
        [".sh"] = "shell", [".bash"] = "shell", [".zsh"] = "shell",
        [".ps1"] = "powershell", [".psm1"] = "powershell", [".psd1"] = "powershell",
        [".bat"] = "bat", [".cmd"] = "bat", [".sql"] = "sql",
        [".ini"] = "ini", [".cfg"] = "ini", [".conf"] = "ini", [".toml"] = "ini", [".properties"] = "ini",
        [".lua"] = "lua", [".swift"] = "swift", [".kt"] = "kotlin", [".kts"] = "kotlin",
        [".scala"] = "scala", [".r"] = "r", [".dart"] = "dart", [".graphql"] = "graphql", [".gql"] = "graphql",
        [".proto"] = "proto", [".dockerfile"] = "dockerfile", [".txt"] = "plaintext", [".log"] = "plaintext",
        [".gitignore"] = "plaintext", [".gitattributes"] = "plaintext", [".editorconfig"] = "ini",
        [".env"] = "ini", [".csv"] = "plaintext", [".tsv"] = "plaintext",
    };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".gif", ".webp", ".bmp", ".ico", ".svg", ".avif",
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp3", ".wav", ".flac", ".ogg", ".m4a", ".aac",
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".webm", ".ogv", ".m4v",
    };

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".ts", ".mts", ".cts", ".tsx", ".js", ".mjs", ".cjs", ".jsx", ".json", ".jsonc", ".json5",
        ".html", ".htm", ".vue", ".svelte", ".css", ".scss", ".less", ".xml", ".svg", ".csproj",
        ".props", ".targets", ".xaml", ".plist", ".yaml", ".yml", ".cs", ".c", ".h", ".cpp", ".cc",
        ".cxx", ".hpp", ".go", ".rs", ".py", ".pyw", ".java", ".php", ".rb", ".sh", ".bash", ".zsh",
        ".ps1", ".psm1", ".psd1", ".bat", ".cmd", ".sql", ".ini", ".cfg", ".conf", ".toml",
        ".properties", ".lua", ".swift", ".kt", ".kts", ".scala", ".r", ".dart", ".graphql", ".gql",
        ".proto", ".dockerfile", ".env",
    };

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif",
        [".webp"] = "image/webp", [".bmp"] = "image/bmp", [".ico"] = "image/x-icon", [".svg"] = "image/svg+xml",
        [".avif"] = "image/avif", [".pdf"] = "application/pdf",
        [".mp3"] = "audio/mpeg", [".wav"] = "audio/wav", [".flac"] = "audio/flac", [".ogg"] = "audio/ogg",
        [".m4a"] = "audio/mp4", [".aac"] = "audio/aac",
        [".mp4"] = "video/mp4", [".webm"] = "video/webm", [".ogv"] = "video/ogg", [".m4v"] = "video/mp4",
        [".html"] = "text/html; charset=utf-8", [".htm"] = "text/html; charset=utf-8",
        [".css"] = "text/css; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".json"] = "application/json; charset=utf-8", [".txt"] = "text/plain; charset=utf-8",
        [".md"] = "text/plain; charset=utf-8", [".woff"] = "font/woff", [".woff2"] = "font/woff2",
        [".ttf"] = "font/ttf", [".otf"] = "font/otf",
    };

    public static string GetExtension(string path)
    {
        string name = Path.GetFileName(path);
        // .gitignore / .env 这类点文件整体视作扩展名
        if (name.StartsWith('.') && name.IndexOf('.', 1) < 0)
            return name.ToLowerInvariant();
        if (string.Equals(name, "Dockerfile", StringComparison.OrdinalIgnoreCase))
            return ".dockerfile";
        return Path.GetExtension(name).ToLowerInvariant();
    }

    public static string DetectLanguage(string path)
    {
        string ext = GetExtension(path);
        return Languages.TryGetValue(ext, out string? lang) ? lang : "plaintext";
    }

    /// <summary>返回 code / text / markdown / image / pdf / audio / video / binary。</summary>
    public static string DetectKind(string path, byte[]? head = null)
    {
        string ext = GetExtension(path);
        if (ext is ".md" or ".markdown")
            return "markdown";
        if (ext == ".pdf")
            return "pdf";
        if (ImageExtensions.Contains(ext))
            return "image";
        if (AudioExtensions.Contains(ext))
            return "audio";
        if (VideoExtensions.Contains(ext))
            return "video";
        if (head is not null && EncodingService.LooksBinary(head))
            return "binary";
        if (CodeExtensions.Contains(ext))
            return "code";
        return "text";
    }

    public static string GetContentType(string path)
    {
        string ext = GetExtension(path);
        return ContentTypes.TryGetValue(ext, out string? type) ? type : "application/octet-stream";
    }
}
