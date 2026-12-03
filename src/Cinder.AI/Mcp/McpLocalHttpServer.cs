using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cinder.AI.Mcp;

/// <summary>
/// Loopback-only, bearer-authenticated HTTP/1.1 transport for <see cref="McpServer"/>.
/// Uses <see cref="TcpListener"/> on <see cref="IPAddress.Loopback"/> so it needs no Windows
/// http.sys URLACL registration and works identically on Windows, Linux, and macOS.
/// Security controls:
/// - Binds strictly to <c>127.0.0.1:&lt;port&gt;</c> (never wildcard/LAN).
/// - Requires <c>Authorization: Bearer &lt;token&gt;</c> checked in constant time.
/// - Rejects any non-loopback <c>Origin</c> header to block browser CSRF / DNS rebinding.
/// - Enforces a 16 KiB header cap and 256 KiB request body limit.
/// </summary>
public sealed class McpLocalHttpServer : IAsyncDisposable
{
    public const int MaxHeaderBytes = 16 * 1024;
    public const int MaxRequestBodyBytes = 256 * 1024;

    private readonly McpServer _server;
    private readonly TcpListener _listener;
    private readonly byte[] _tokenBytes;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private volatile bool _running;

    public int Port { get; private set; }
    public string EndpointUrl => $"http://127.0.0.1:{Port}/mcp";
    public string BearerToken { get; }
    public bool IsRunning => _running;

    public McpLocalHttpServer(McpServer server, int port = 47821, string? bearerToken = null)
    {
        _server = server ?? throw new ArgumentNullException(nameof(server));
        if (port != 0 && port is < 1024 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), "Port must be 0 (ephemeral) or between 1024 and 65535.");
        }
        Port = port;
        BearerToken = string.IsNullOrWhiteSpace(bearerToken)
            ? Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
            : bearerToken;
        _tokenBytes = Encoding.UTF8.GetBytes(BearerToken);
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public void Start()
    {
        if (_running)
        {
            return;
        }
        _cts = new CancellationTokenSource();
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _running = true;
        _loopTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    public async Task StopAsync()
    {
        if (!_running && _cts is null)
        {
            return;
        }
        _running = false;
        try
        {
            _cts?.Cancel();
        }
        catch { /* shutting down */ }

        try
        {
            _listener.Stop();
        }
        catch { /* shutting down */ }

        if (_loopTask is not null)
        {
            try
            {
                await _loopTask.ConfigureAwait(false);
            }
            catch { /* expected on shutdown */ }
            _loopTask = null;
        }
        _cts?.Dispose();
        _cts = null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(_tokenBytes);
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _running)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            client.ReceiveTimeout = 30_000;
            client.SendTimeout = 30_000;
            await using var stream = client.GetStream();

            try
            {
                var req = await ReadHttpRequestAsync(stream, ct).ConfigureAwait(false);
                if (req is null)
                {
                    await WriteResponseAsync(stream, 400, "Bad Request", "text/plain; charset=utf-8", "Bad request.", ct).ConfigureAwait(false);
                    return;
                }
                if (req.TooLarge)
                {
                    await WriteResponseAsync(stream, 413, "Payload Too Large", "text/plain; charset=utf-8", "Request too large.", ct).ConfigureAwait(false);
                    return;
                }

                // Block browser-initiated cross-origin / DNS-rebinding calls.
                if (req.Headers.TryGetValue("origin", out var origin) && !string.IsNullOrEmpty(origin) && !IsLoopbackOrigin(origin))
                {
                    await WriteResponseAsync(stream, 403, "Forbidden", "text/plain; charset=utf-8", "Forbidden origin.", ct).ConfigureAwait(false);
                    return;
                }

                // Require constant-time bearer auth on every request.
                req.Headers.TryGetValue("authorization", out var authHeader);
                if (!IsAuthorized(authHeader))
                {
                    await WriteResponseAsync(
                        stream, 401, "Unauthorized", "text/plain; charset=utf-8", "Unauthorized.", ct,
                        extraHeaders: "WWW-Authenticate: Bearer realm=\"Cinder MCP\"\r\n").ConfigureAwait(false);
                    return;
                }

                if (req.Path == "/health" && req.Method == "GET")
                {
                    await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", """{"status":"ok"}""", ct).ConfigureAwait(false);
                    return;
                }

                if (req.Path != "/mcp" || req.Method != "POST")
                {
                    await WriteResponseAsync(stream, 404, "Not Found", "text/plain; charset=utf-8", "Not found. POST JSON-RPC 2.0 to /mcp.", ct).ConfigureAwait(false);
                    return;
                }

                var reply = await _server.HandleMessageAsync(req.Body, ct).ConfigureAwait(false);
                if (reply is null)
                {
                    await WriteResponseAsync(stream, 202, "Accepted", "text/plain; charset=utf-8", "", ct).ConfigureAwait(false);
                    return;
                }

                await WriteResponseAsync(stream, 200, "OK", "application/json; charset=utf-8", reply, ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                try
                {
                    await WriteResponseAsync(stream, 500, "Internal Server Error", "text/plain; charset=utf-8", "Internal error.", ct).ConfigureAwait(false);
                }
                catch { /* client disconnected */ }
            }
        }
    }

    private static async Task<ParsedHttpRequest?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[4096];
        using var headerMs = new MemoryStream();
        int headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }
            headerMs.Write(buffer, 0, read);
            if (headerMs.Length > MaxHeaderBytes + MaxRequestBodyBytes)
            {
                return ParsedHttpRequest.PayloadTooLarge;
            }
            headerEnd = FindHeaderTerminator(headerMs.GetBuffer(), (int)headerMs.Length);
            if (headerEnd < 0 && headerMs.Length > MaxHeaderBytes)
            {
                return ParsedHttpRequest.PayloadTooLarge;
            }
        }

        var raw = headerMs.GetBuffer();
        var headerText = Encoding.ASCII.GetString(raw, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.None);
        if (lines.Length == 0)
        {
            return null;
        }
        var reqLine = lines[0].Split(' ');
        if (reqLine.Length < 2)
        {
            return null;
        }
        var method = reqLine[0].ToUpperInvariant();
        var path = reqLine[1].Split('?')[0];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
            {
                headers[lines[i][..colon].Trim().ToLowerInvariant()] = lines[i][(colon + 1)..].Trim();
            }
        }

        var contentLength = 0;
        if (headers.TryGetValue("content-length", out var clText))
        {
            if (!int.TryParse(clText, out contentLength) || contentLength < 0)
            {
                return null;
            }
            if (contentLength > MaxRequestBodyBytes)
            {
                return ParsedHttpRequest.PayloadTooLarge;
            }
        }

        var bodyStart = headerEnd + 4;
        var alreadyHave = (int)headerMs.Length - bodyStart;
        var bodyBytes = new byte[contentLength];
        if (alreadyHave > 0 && contentLength > 0)
        {
            var copy = Math.Min(alreadyHave, contentLength);
            Buffer.BlockCopy(raw, bodyStart, bodyBytes, 0, copy);
        }

        var offset = Math.Min(alreadyHave, contentLength);
        while (offset < contentLength)
        {
            var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, contentLength - offset), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }
            offset += read;
        }

        var body = contentLength == 0 ? "" : Encoding.UTF8.GetString(bodyBytes);
        return new ParsedHttpRequest(method, path, headers, body, TooLarge: false);
    }

    private static int FindHeaderTerminator(byte[] buf, int len)
    {
        for (var i = 0; i <= len - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private bool IsAuthorized(string? header)
    {
        if (string.IsNullOrWhiteSpace(header) || !header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        var supplied = Encoding.UTF8.GetBytes(header[7..].Trim());
        return supplied.Length == _tokenBytes.Length
               && CryptographicOperations.FixedTimeEquals(supplied, _tokenBytes);
    }

    private static bool IsLoopbackOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.IsLoopback;

    private static async Task WriteResponseAsync(
        NetworkStream stream,
        int statusCode,
        string reason,
        string contentType,
        string body,
        CancellationToken ct,
        string extraHeaders = "")
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var head = $"HTTP/1.1 {statusCode} {reason}\r\n" +
                   $"Content-Type: {contentType}\r\n" +
                   $"Content-Length: {bodyBytes.Length}\r\n" +
                   "Connection: close\r\n" +
                   extraHeaders +
                   "\r\n";
        var headBytes = Encoding.ASCII.GetBytes(head);
        await stream.WriteAsync(headBytes, ct).ConfigureAwait(false);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct).ConfigureAwait(false);
        }
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed record ParsedHttpRequest(
        string Method,
        string Path,
        Dictionary<string, string> Headers,
        string Body,
        bool TooLarge)
    {
        public static ParsedHttpRequest PayloadTooLarge { get; } =
            new("", "", new Dictionary<string, string>(), "", TooLarge: true);
    }
}

/// <summary>
/// Persists the active local MCP endpoint + session bearer token so <c>cinder-cli mcp --attach</c>
/// can connect to the running Cinder desktop window without pasting secrets into config files.
/// </summary>
public sealed record McpSessionInfo(int Port, string EndpointUrl, string Token, int ProcessId, DateTimeOffset StartedUtc)
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static string DefaultSessionPath() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cinder",
            "mcp-session.json");

    public static void Write(McpSessionInfo info, string? path = null)
    {
        var target = path ?? DefaultSessionPath();
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var text = JsonSerializer.Serialize(info, Json);
        File.WriteAllText(target, text, Encoding.UTF8);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(target, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { /* best effort on non-POSIX filesystems */ }
        }
    }

    public static McpSessionInfo? TryRead(string? path = null)
    {
        var target = path ?? DefaultSessionPath();
        if (!File.Exists(target))
        {
            return null;
        }
        try
        {
            return JsonSerializer.Deserialize<McpSessionInfo>(File.ReadAllText(target, Encoding.UTF8), Json);
        }
        catch
        {
            return null;
        }
    }

    public static void TryDelete(string? path = null)
    {
        var target = path ?? DefaultSessionPath();
        try
        {
            if (File.Exists(target))
            {
                File.Delete(target);
            }
        }
        catch { /* shutting down */ }
    }
}
