using System.IO;
using Microsoft.Web.WebView2.Core;
using SigxorWorkbench.Core.Files.Services;

namespace SigxorWorkbench.Host.WebShell;

/// <summary>
/// 给 SPA 提供工作空间内的媒体文件（图片 / PDF / 音频 / 视频）。
/// 通过 https://files.local/get?workspaceId=...&amp;path=... 访问，宿主按工作空间根目录做白名单与越界校验，支持 Range。
/// 技能目录内的媒体文件通过 https://files.local/skill?workspaceId=...&amp;source=...&amp;dirName=...&amp;path=... 访问。
/// </summary>
internal sealed class WebResourceServer : IDisposable
{
    public const string FileHost = "files.local";
    public const string FileOrigin = "https://files.local";

    private const string CorsHeaders =
        "Access-Control-Allow-Origin: *\r\n" +
        "Access-Control-Allow-Methods: GET, OPTIONS\r\n" +
        "Access-Control-Allow-Headers: Range\r\n" +
        "Access-Control-Expose-Headers: Content-Range, Content-Length, Accept-Ranges\r\n";

    private readonly CoreWebView2Environment _environment;
    private readonly Func<string, string, string?> _resolve;
    private readonly Func<string, string?> _resolveIcon;
    private readonly Func<string, string, string, string, string?> _resolveSkill;
    private CoreWebView2? _core;

    /// <param name="resolve">(workspaceId, relativePath) → 绝对路径；非法或越界时返回 null。</param>
    /// <param name="resolveIcon">图标文件名 → 图标目录内的绝对路径；非法时返回 null。</param>
    /// <param name="resolveSkill">(workspaceId, source, dirName, relativePath) → 技能目录内绝对路径；非法或越界时返回 null。</param>
    public WebResourceServer(
        CoreWebView2Environment environment,
        Func<string, string, string?> resolve,
        Func<string, string?> resolveIcon,
        Func<string, string, string, string, string?> resolveSkill)
    {
        _environment = environment;
        _resolve = resolve;
        _resolveIcon = resolveIcon;
        _resolveSkill = resolveSkill;
    }

    public void Attach(CoreWebView2 core)
    {
        _core = core;
        core.AddWebResourceRequestedFilter(FileOrigin + "/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            if (_core is null || !Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out Uri? uri))
                return;
            if (!string.Equals(uri.Host, FileHost, StringComparison.OrdinalIgnoreCase))
                return;

            if (string.Equals(e.Request.Method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
            {
                e.Response = _environment.CreateWebResourceResponse(null, 204, "No Content", CorsHeaders);
                return;
            }

            string? full = null;
            try
            {
                if (string.Equals(uri.AbsolutePath, "/icon", StringComparison.OrdinalIgnoreCase))
                {
                    string iconName = GetQueryValue(uri.Query, "name") ?? "";
                    full = _resolveIcon(iconName);
                }
                else if (string.Equals(uri.AbsolutePath, "/skill", StringComparison.OrdinalIgnoreCase))
                {
                    string workspaceId = GetQueryValue(uri.Query, "workspaceId") ?? "";
                    string source = GetQueryValue(uri.Query, "source") ?? "";
                    string dirName = GetQueryValue(uri.Query, "dirName") ?? "";
                    string relPath = GetQueryValue(uri.Query, "path") ?? "";
                    full = _resolveSkill(workspaceId, source, dirName, relPath);
                }
                else
                {
                    string workspaceId = GetQueryValue(uri.Query, "workspaceId") ?? "";
                    string relPath = GetQueryValue(uri.Query, "path") ?? "";
                    full = _resolve(workspaceId, relPath);
                }
            }
            catch
            {
                full = null;
            }
            if (string.IsNullOrEmpty(full) || !File.Exists(full))
            {
                e.Response = _environment.CreateWebResourceResponse(null, 403, "Forbidden", CorsHeaders);
                return;
            }

            // 带 FileShare.Delete：预览持有句柄期间不阻塞其他进程（或本进程）删除文件
            FileStream stream = new(full, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Write | FileShare.Delete);
            long length = stream.Length;
            string contentType = FileTypeDetector.GetContentType(full);

            string? range = null;
            try
            {
                range = e.Request.Headers.GetHeader("Range");
            }
            catch
            {
                // 没有 Range 头时 GetHeader 会抛异常
            }
            bool ranged = TryParseRange(range, length, out long start, out long end);
            if (ranged)
            {
                stream.Seek(start, SeekOrigin.Begin);
                long count = end - start + 1;
                string headers =
                    CorsHeaders +
                    $"Content-Type: {contentType}\r\n" +
                    "Accept-Ranges: bytes\r\n" +
                    $"Content-Length: {count}\r\n" +
                    $"Content-Range: bytes {start}-{end}/{length}\r\n" +
                    "Cache-Control: no-store\r\n";
                e.Response = _environment.CreateWebResourceResponse(
                    new RangeReadStream(stream, count), 206, "Partial Content", headers);
                return;
            }

            string fullHeaders =
                CorsHeaders +
                $"Content-Type: {contentType}\r\n" +
                "Accept-Ranges: bytes\r\n" +
                $"Content-Length: {length}\r\n" +
                "Cache-Control: no-store\r\n";
            e.Response = _environment.CreateWebResourceResponse(stream, 200, "OK", fullHeaders);
        }
        catch
        {
            try
            {
                e.Response = _environment.CreateWebResourceResponse(null, 404, "Not Found", CorsHeaders);
            }
            catch
            {
                // ignore
            }
        }
    }

    private static string? GetQueryValue(string query, string key)
    {
        foreach (string part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int index = part.IndexOf('=');
            string name = index < 0 ? part : part[..index];
            if (!string.Equals(Uri.UnescapeDataString(name), key, StringComparison.OrdinalIgnoreCase))
                continue;
            return index < 0 ? "" : Uri.UnescapeDataString(part[(index + 1)..]);
        }
        return null;
    }

    private static bool TryParseRange(string? header, long length, out long start, out long end)
    {
        start = 0;
        end = length - 1;
        if (length <= 0 || string.IsNullOrWhiteSpace(header)
            || !header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
            return false;

        string spec = header["bytes=".Length..].Split(',')[0].Trim();
        int dash = spec.IndexOf('-');
        if (dash < 0)
            return false;

        string startText = spec[..dash];
        string endText = spec[(dash + 1)..];
        if (startText.Length == 0)
        {
            if (!long.TryParse(endText, out long suffix) || suffix <= 0)
                return false;
            start = Math.Max(0, length - suffix);
            end = length - 1;
            return true;
        }
        if (!long.TryParse(startText, out start) || start < 0 || start >= length)
            return false;
        if (endText.Length > 0)
        {
            if (!long.TryParse(endText, out end))
                return false;
        }
        else
        {
            end = length - 1;
        }
        if (end >= length)
            end = length - 1;
        return start <= end;
    }

    public void Dispose()
    {
        if (_core is not null)
        {
            try
            {
                _core.WebResourceRequested -= OnWebResourceRequested;
                _core.RemoveWebResourceRequestedFilter(FileOrigin + "/*", CoreWebView2WebResourceContext.All);
            }
            catch
            {
                // 进程退出路径，忽略
            }
            _core = null;
        }
    }

    private sealed class RangeReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _length;
        private long _read;

        public RangeReadStream(Stream inner, long length)
        {
            _inner = inner;
            _length = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => _length;

        public override long Position
        {
            get => _read;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            long remaining = _length - _read;
            if (remaining <= 0)
                return 0;
            int read = _inner.Read(buffer, offset, (int)Math.Min(count, remaining));
            _read += read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            long remaining = _length - _read;
            if (remaining <= 0)
                return ValueTask.FromResult(0);
            return ReadAsyncCore(buffer, remaining, cancellationToken);
        }

        private async ValueTask<int> ReadAsyncCore(Memory<byte> buffer, long remaining, CancellationToken cancellationToken)
        {
            int read = await _inner.ReadAsync(
                buffer[..(int)Math.Min(buffer.Length, remaining)], cancellationToken).ConfigureAwait(false);
            _read += read;
            return read;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                _inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
