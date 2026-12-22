using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Cinder.AI;
using Cinder.AI.Mcp;
using Cinder.Core.Cases;
using Cinder.Core.Custody;
using Cinder.Core.Hashing;
using Cinder.Core.Signatures;

namespace Cinder.Cli;

/// <summary>
/// Implements <c>cinder-cli mcp</c>:
/// - <c>--attach</c>: stdio-to-HTTP proxy that connects MCP clients (Claude Desktop, Cursor,
///   Codex) to a running Cinder desktop window via <c>mcp-session.json</c>.
/// - default / <c>--case &lt;path&gt;</c>: standalone headless MCP server over stdio exposing
///   read-only forensic tools (hashing, signature scan, custody verification, case bookmarks).
/// </summary>
public static class McpCommand
{
    private static readonly JsonSerializerOptions PrettyJson = new() { WriteIndented = true };

    public static async Task<int> RunAsync(string[] args, TextReader input, TextWriter output, TextWriter error, CancellationToken ct = default)
    {
        if (args.Contains("--attach", StringComparer.OrdinalIgnoreCase))
        {
            return await RunAttachProxyAsync(input, output, error, ct).ConfigureAwait(false);
        }

        string? casePath = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--case")
            {
                casePath = args[i + 1];
                break;
            }
        }

        var telemetry = new WorkspaceTelemetryBus();
        var registry = new CinderToolRegistry(telemetry);
        RegisterHeadlessTools(registry, casePath);

        var server = new McpServer(registry, telemetry, serverName: "cinder-cli-mcp", serverVersion: "0.2.0");
        await server.RunStdioAsync(input, output, ct).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> RunAttachProxyAsync(TextReader input, TextWriter output, TextWriter error, CancellationToken ct)
    {
        var session = McpSessionInfo.TryRead();
        if (session is null || string.IsNullOrWhiteSpace(session.EndpointUrl) || string.IsNullOrWhiteSpace(session.Token))
        {
            await error.WriteLineAsync("cinder-cli mcp --attach: no active Cinder desktop MCP session found. Open Cinder and enable MCP Server in Settings.").ConfigureAwait(false);
            return 2;
        }

        if (!Uri.TryCreate(session.EndpointUrl, UriKind.Absolute, out var endpoint) || !endpoint.IsLoopback)
        {
            await error.WriteLineAsync("cinder-cli mcp --attach: refusing non-loopback MCP session endpoint.").ConfigureAwait(false);
            return 2;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);

        while (!ct.IsCancellationRequested)
        {
            var line = await input.ReadLineAsync(ct).ConfigureAwait(false);
            if (line is null)
            {
                break;
            }
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            try
            {
                using var content = new StringContent(line, Encoding.UTF8, "application/json");
                using var resp = await http.PostAsync(endpoint, content, ct).ConfigureAwait(false);
                if (resp.StatusCode == System.Net.HttpStatusCode.Accepted)
                {
                    continue; // notification
                }
                var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                {
                    await error.WriteLineAsync($"cinder-cli mcp --attach: HTTP {(int)resp.StatusCode}: {body}").ConfigureAwait(false);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(body))
                {
                    await output.WriteLineAsync(body.AsMemory(), ct).ConfigureAwait(false);
                    await output.FlushAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                await error.WriteLineAsync($"cinder-cli mcp --attach: connection failed ({ex.Message}).").ConfigureAwait(false);
                return 2;
            }
        }

        return 0;
    }

    private static void RegisterHeadlessTools(CinderToolRegistry registry, string? defaultCasePath)
    {
        registry.Register(new CinderRegisteredTool(
            new AiToolDefinition(
                "hash_file",
                "Compute MD5, SHA-1, SHA-256, and BLAKE3 digests of an existing file.",
                """{"type":"object","properties":{"path":{"type":"string","description":"Path to file"}},"required":["path"]}""",
                RequiresApproval: false,
                IsReadOnly: true),
            args => $"Hash file {GetString(args, "path")}",
            async (args, ct) =>
            {
                var path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return new CinderToolExecution(false, $"File not found: {path}", "hash_file: not found");
                }
                var svc = new HashService();
                HashAlgorithmKind[] algos = [HashAlgorithmKind.Md5, HashAlgorithmKind.Sha1, HashAlgorithmKind.Sha256, HashAlgorithmKind.Blake3];
                var res = await svc.ComputeFileAsync(path, algos, ct: ct).ConfigureAwait(false);
                var json = JsonSerializer.Serialize(new
                {
                    path,
                    bytes = res.BytesHashed,
                    md5 = res.Md5,
                    sha1 = res.Sha1,
                    sha256 = res.Sha256,
                    blake3 = res.Blake3,
                }, PrettyJson);
                return new CinderToolExecution(true, json, $"hashed {Path.GetFileName(path)} ({res.BytesHashed:N0} bytes)");
            }));

        registry.Register(new CinderRegisteredTool(
            new AiToolDefinition(
                "identify_signature",
                "Identify a file's magic-byte signature from its header bytes.",
                """{"type":"object","properties":{"path":{"type":"string","description":"Path to file"}},"required":["path"]}""",
                RequiresApproval: false,
                IsReadOnly: true),
            args => $"Identify signature of {GetString(args, "path")}",
            (args, _) =>
            {
                var path = GetString(args, "path");
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return Task.FromResult(new CinderToolExecution(false, $"File not found: {path}", "identify_signature: not found"));
                }
                var bytes = new byte[Math.Min(new FileInfo(path).Length, 0x10000)];
                using (var fs = File.OpenRead(path))
                {
                    fs.ReadExactly(bytes);
                }
                var scanner = new SignatureScanner();
                var hits = scanner.Scan(bytes).Select(h => new
                {
                    label = h.Signature.Label,
                    extension = h.Signature.Extension,
                    offset = h.Offset,
                }).ToArray();
                if (hits.Length == 0)
                {
                    return Task.FromResult(new CinderToolExecution(true, "No known signature matched.", "identify_signature: unknown"));
                }
                var json = JsonSerializer.Serialize(new { path, matches = hits }, PrettyJson);
                return Task.FromResult(new CinderToolExecution(true, json, $"signature {hits[0].label} ({hits.Length} match(es))"));
            }));

        registry.Register(new CinderRegisteredTool(
            new AiToolDefinition(
                "verify_custody",
                "Verify the SHA-256 chain-of-custody log in a Cinder case SQLite file.",
                """{"type":"object","properties":{"case_path":{"type":"string","description":"Path to .cinder case file (optional if --case was passed)"}}}""",
                RequiresApproval: false,
                IsReadOnly: true),
            args => $"Verify custody chain for {GetString(args, "case_path") ?? defaultCasePath}",
            async (args, _) =>
            {
                var path = GetString(args, "case_path") ?? defaultCasePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return new CinderToolExecution(false, "Provide case_path to an existing .cinder file.", "verify_custody: missing case");
                }
                using var outWriter = new StringWriter();
                using var errWriter = new StringWriter();
                var code = await CustodyVerifyCommand.RunAsync(path, outWriter, errWriter).ConfigureAwait(false);
                var combined = (outWriter.ToString() + "\n" + errWriter.ToString()).Trim();
                return new CinderToolExecution(code == 0, combined, $"custody verify exit={code}");
            }));

        registry.Register(new CinderRegisteredTool(
            new AiToolDefinition(
                "read_case_summary",
                "List cases, bookmarks, and recent custody entries in a .cinder SQLite file.",
                """{"type":"object","properties":{"case_path":{"type":"string","description":"Path to .cinder case file (optional if --case was passed)"}}}""",
                RequiresApproval: false,
                IsReadOnly: true),
            args => $"Read case summary for {GetString(args, "case_path") ?? defaultCasePath}",
            async (args, ct) =>
            {
                var path = GetString(args, "case_path") ?? defaultCasePath;
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    return new CinderToolExecution(false, "Provide case_path to an existing .cinder file.", "read_case_summary: missing case");
                }
                var store = CaseStore.OpenReadOnly(path);
                var c = await new CaseService(store, new CustodyLog(store)).GetFirstAsync(ct).ConfigureAwait(false);
                if (c is null)
                {
                    return new CinderToolExecution(true, "No case row found in this file.", "read_case_summary: empty");
                }
                var bms = await new BookmarkStore(store).ListAsync(c.Id, ct).ConfigureAwait(false);
                var entries = await new CustodyLog(store).ListAsync(c.Id, ct).ConfigureAwait(false);
                var summary = new
                {
                    id = c.Id,
                    name = c.Name,
                    examiner = c.Examiner,
                    bookmark_count = bms.Count,
                    bookmarks = bms.TakeLast(20).Select(b => new { b.Id, b.Tool, b.Title, b.Note }).ToArray(),
                    custody_count = entries.Count,
                    recent_custody = entries.TakeLast(10).Select(e => new { e.Sequence, e.TimestampUtc, e.Action, e.DetailsJson }).ToArray(),
                };
                return new CinderToolExecution(true, JsonSerializer.Serialize(summary, PrettyJson), $"read case '{c.Name}'");
            }));
    }

    private static string? GetString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
}
