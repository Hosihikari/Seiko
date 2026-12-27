using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Seiko.Tests;

internal sealed class TestHttpServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    private readonly string _root;
    private readonly List<string?> _authorizations = [];
    private readonly List<string?> _userAgents = [];
    private readonly List<(string Method, string Path)> _requests = [];
    private readonly List<string> _pathPrefixes = [];
    private readonly Dictionary<string, (int Status, string Reason)> _statusOverrides = new(
        StringComparer.Ordinal
    );

    public TestHttpServer(string root)
    {
        _root = Path.GetFullPath(root);
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}/";
        _loop = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    public int TruncateBodyResponses { get; set; }

    public string TruncateBodyPath { get; set; } = "";

    // When set, matching GET bodies are plain bytes labeled as gzip, which
    // makes automatic decompression fail while reading the response body.
    public string CorruptGzipPath { get; set; } = "";

    // When set, matching GET bodies send headers plus one byte and then wait
    // for this long before finishing (or forever when the delay is large).
    public string StallBodyPath { get; set; } = "";

    public TimeSpan StallDelay { get; set; } = TimeSpan.FromSeconds(30);

    public string UnknownLengthPath { get; set; } = "";

    // When set, matching responses carry Last-Modified instead of ETag, the
    // way a plain static file server answers.
    public string LastModifiedOnlyPath { get; set; } = "";

    public IReadOnlyList<string?> UserAgents
    {
        get
        {
            lock (_userAgents)
            {
                return _userAgents.ToList();
            }
        }
    }

    public IReadOnlyList<string?> Authorizations
    {
        get
        {
            lock (_authorizations)
            {
                return _authorizations.ToList();
            }
        }
    }

    // Serves the same files under one or more URL path prefixes, so a test
    // can configure a source whose index URL carries an arbitrary path shape
    // without mirroring that shape in the temporary filesystem.
    public void AddPathPrefix(string prefix)
    {
        lock (_pathPrefixes)
        {
            _pathPrefixes.Add(prefix);
        }
    }

    // Answers a request path with a non-404 status, independent of files.
    public void OverrideStatus(string path, int status, string reason)
    {
        lock (_statusOverrides)
        {
            _statusOverrides[path] = (status, reason);
        }
    }

    public IReadOnlyList<(string Method, string Path)> Requests
    {
        get
        {
            lock (_requests)
            {
                return _requests.ToList();
            }
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleAsync(client), _cts.Token);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var requestLine = await reader.ReadLineAsync();
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
            {
                var separator = line.IndexOf(':');
                if (separator > 0)
                {
                    headers[line[..separator].Trim()] = line[(separator + 1)..].Trim();
                }
            }

            lock (_userAgents)
            {
                _userAgents.Add(headers.TryGetValue("User-Agent", out var agent) ? agent : null);
            }

            lock (_authorizations)
            {
                _authorizations.Add(
                    headers.TryGetValue("Authorization", out var authorization)
                        ? authorization
                        : null
                );
            }

            var parts = requestLine?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var method = parts?.ElementAtOrDefault(0) ?? "GET";
            var path = parts?.ElementAtOrDefault(1) ?? "/";
            var queryIndex = path.IndexOf('?');
            if (queryIndex >= 0)
            {
                path = path[..queryIndex];
            }

            if (path == "/")
            {
                path = "/index.json";
            }

            lock (_requests)
            {
                _requests.Add((method, path));
            }

            (int Status, string Reason)? statusOverride;
            lock (_statusOverrides)
            {
                statusOverride = _statusOverrides.TryGetValue(path, out var value)
                    ? value
                    : null;
            }

            if (statusOverride is { } overridden)
            {
                await WriteResponseAsync(
                    stream,
                    $"{overridden.Status} {overridden.Reason}",
                    [],
                    null
                );
                return;
            }

            string relative;
            lock (_pathPrefixes)
            {
                var prefix = _pathPrefixes.FirstOrDefault(candidate =>
                    path.StartsWith(candidate, StringComparison.Ordinal)
                );
                relative = prefix is null ? path : path[prefix.Length..];
            }

            relative = Uri.UnescapeDataString(relative.TrimStart('/'))
                .Replace('/', Path.DirectorySeparatorChar);
            var file = Path.GetFullPath(Path.Combine(_root, relative));
            if (
                !file.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || !File.Exists(file)
            )
            {
                await WriteResponseAsync(stream, "404 Not Found", [], null);
                return;
            }

            var bytes = await File.ReadAllBytesAsync(file);
            var etag = "\"" + Convert.ToHexString(SHA256.HashData(bytes)) + "\"";
            var extra = new Dictionary<string, string> { ["Accept-Ranges"] = "bytes" };
            if (
                LastModifiedOnlyPath.Length > 0
                && relative
                    .Replace('\\', '/')
                    .Contains(LastModifiedOnlyPath, StringComparison.Ordinal)
            )
            {
                extra["Last-Modified"] = File.GetLastWriteTimeUtc(file).ToString("R");
            }
            else
            {
                extra["ETag"] = etag;
            }

            if (
                method != "HEAD"
                && CorruptGzipPath.Length > 0
                && relative.Replace('\\', '/').Contains(CorruptGzipPath, StringComparison.Ordinal)
            )
            {
                var compressedHeaders = new Dictionary<string, string>(extra)
                {
                    ["Content-Encoding"] = "gzip",
                };
                await WriteResponseAsync(
                    stream,
                    "200 OK",
                    Encoding.ASCII.GetBytes("not gzip"),
                    compressedHeaders
                );
                return;
            }

            if (method == "HEAD")
            {
                var unknownLength =
                    UnknownLengthPath.Length > 0
                    && relative.Contains(UnknownLengthPath, StringComparison.Ordinal);
                await WriteResponseAsync(
                    stream,
                    "200 OK",
                    [],
                    extra,
                    bytes.Length,
                    omitContentLength: unknownLength
                );
                return;
            }

            if (
                StallBodyPath.Length > 0
                && relative.Replace('\\', '/').Contains(StallBodyPath, StringComparison.Ordinal)
            )
            {
                var header =
                    $"HTTP/1.1 200 OK\r\nContent-Length: {bytes.Length}\r\n"
                    + (
                        extra.Count > 0
                            ? string.Concat(extra.Select(pair => $"{pair.Key}: {pair.Value}\r\n"))
                            : ""
                    )
                    + "Connection: close\r\n\r\n";
                var head = Encoding.ASCII.GetBytes(header);
                await stream.WriteAsync(head);
                await stream.WriteAsync(bytes.AsMemory(0, 1));
                await stream.FlushAsync();
                await Task.Delay(StallDelay, _cts.Token);
                if (bytes.Length > 1)
                {
                    await stream.WriteAsync(bytes.AsMemory(1));
                    await stream.FlushAsync();
                }

                return;
            }

            if (
                TruncateBodyResponses > 0
                && relative.Replace('\\', '/').Contains(TruncateBodyPath, StringComparison.Ordinal)
                && !headers.ContainsKey("Range")
            )
            {
                TruncateBodyResponses--;
                await WriteResponseAsync(
                    stream,
                    "200 OK",
                    bytes[..(bytes.Length / 2)],
                    extra,
                    bytes.Length
                );
                return;
            }

            if (
                headers.TryGetValue("Range", out var range)
                && TryParseRange(range, bytes.Length, out var start, out var end)
            )
            {
                var chunk = bytes[start..(end + 1)];
                extra["Content-Range"] = $"bytes {start}-{end}/{bytes.Length}";
                await WriteResponseAsync(stream, "206 Partial Content", chunk, extra);
                return;
            }

            await WriteResponseAsync(stream, "200 OK", bytes, extra);
        }
    }

    private static bool TryParseRange(string value, int length, out int start, out int end)
    {
        start = 0;
        end = length - 1;
        if (!value.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var spec = value["bytes=".Length..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        var first = spec[..dash];
        var second = spec[(dash + 1)..];
        if (first.Length == 0)
        {
            if (!int.TryParse(second, out var suffix) || suffix <= 0)
            {
                return false;
            }

            start = Math.Max(0, length - suffix);
            return true;
        }

        if (!int.TryParse(first, out start))
        {
            return false;
        }

        if (second.Length > 0)
        {
            if (!int.TryParse(second, out end))
            {
                return false;
            }
        }

        return start >= 0 && start < length && end >= start;
    }

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        string status,
        byte[] body,
        Dictionary<string, string>? extra,
        int? contentLength = null,
        bool omitContentLength = false
    )
    {
        var builder = new StringBuilder().Append("HTTP/1.1 ").Append(status).Append("\r\n");
        if (!omitContentLength)
        {
            builder.Append("Content-Length: ").Append(contentLength ?? body.Length).Append("\r\n");
        }

        builder.Append("Connection: close\r\n");
        if (extra is not null)
        {
            foreach (var (key, value) in extra)
            {
                builder.Append(key).Append(": ").Append(value).Append("\r\n");
            }
        }

        builder.Append("\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(builder.ToString()));
        if (body.Length > 0)
        {
            await stream.WriteAsync(body);
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        try
        {
            _loop.Wait(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Ignore shutdown races.
        }

        _cts.Dispose();
    }
}
