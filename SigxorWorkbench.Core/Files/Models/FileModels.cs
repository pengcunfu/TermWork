namespace SigxorWorkbench.Core.Files.Models;

public sealed class FileEntry
{
    public string Name { get; set; } = "";
    /// <summary>相对工作空间根的路径，统一用正斜杠。</summary>
    public string Path { get; set; } = "";
    public bool IsDir { get; set; }
    public long Size { get; set; }
    public string Kind { get; set; } = "text";
    public string? Ext { get; set; }
}

public sealed class DirectoryListing
{
    public List<FileEntry> Entries { get; set; } = [];
    public bool Truncated { get; set; }
}

public sealed class FileReadResult
{
    public string Path { get; set; } = "";
    public string Kind { get; set; } = "text";
    public string Language { get; set; } = "plaintext";
    public long Size { get; set; }
    public double MtimeMs { get; set; }
    public bool IsBinary { get; set; }
    public bool Truncated { get; set; }
    public string? Content { get; set; }
    public string? Encoding { get; set; }
    public string? Eol { get; set; }
}

public sealed class FileWriteResult
{
    public bool Ok { get; set; }
    public bool Conflict { get; set; }
    public double MtimeMs { get; set; }
    public string? Message { get; set; }
}
