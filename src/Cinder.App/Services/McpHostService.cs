using System.Text.Json;
using Cinder.AI;
using Cinder.AI.Mcp;

namespace Cinder.App.Services;

/// <summary>
/// Manages the local authenticated MCP server for the running Cinder desktop window.
/// Off by default; starts and stops live when the user toggles MCP in Settings.
/// </summary>
public sealed class McpHostService : IAsyncDisposable
{
    private readonly McpServer _mcp;
    private readonly WorkspaceTelemetryBus _telemetry;
    private McpLocalHttpServer? _http;

    public bool IsRunning => _http?.IsRunning == true;
    public int Port => _http?.Port ?? 47821;
    public string? EndpointUrl => _http?.EndpointUrl;
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    public McpHostService(CinderToolRegistry registry, WorkspaceTelemetryBus telemetry)
    {
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _mcp = new McpServer(registry, telemetry);
    }

    public async Task ApplySettingsAsync(CinderSettings settings)
    {
        if (!settings.McpEnabled)
        {
            await StopAsync().ConfigureAwait(false);
            return;
        }

        var port = Math.Clamp(settings.McpPort, 1024, 65535);
        if (_http is not null && _http.IsRunning && _http.Port == port)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        try
        {
            var server = new McpLocalHttpServer(_mcp, port);
            server.Start();
            _http = server;
            LastError = null;

            McpSessionInfo.Write(new McpSessionInfo(
                server.Port,
                server.EndpointUrl,
                server.BearerToken,
                Environment.ProcessId,
                DateTimeOffset.UtcNow));

            _telemetry.Record("APP", "mcp.start", $"MCP server listening on {server.EndpointUrl}");
        }
        catch (Exception ex)
        {
            LastError = $"MCP server could not start on 127.0.0.1:{port}: {ex.Message}";
            Serilog.Log.Warning(ex, "MCP local HTTP server failed to start on port {Port}", port);
            _telemetry.Record("APP", "mcp.error", LastError);
        }
        finally
        {
            StateChanged?.Invoke();
        }
    }

    public async Task StopAsync()
    {
        if (_http is not null)
        {
            await _http.DisposeAsync().ConfigureAwait(false);
            _http = null;
            McpSessionInfo.TryDelete();
            _telemetry.Record("APP", "mcp.stop", "MCP server stopped");
        }
        LastError = null;
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a ready-to-paste MCP client configuration snippet (Claude Desktop, Cursor, etc.)
    /// pointing at <c>Cinder.Cli mcp --attach</c>. Contains no secrets: the attach proxy reads
    /// the ephemeral session token from <c>mcp-session.json</c> at runtime.
    /// </summary>
    public static string BuildClientConfigSnippet()
    {
        var cliPath = FindCliExecutablePath();
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["cinder"] = new
                {
                    command = cliPath,
                    args = new[] { "mcp", "--attach" },
                },
            },
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    private static string FindCliExecutablePath()
    {
        var exeName = OperatingSystem.IsWindows() ? "cinder-cli.exe" : "cinder-cli";
        var besideApp = Path.Combine(AppContext.BaseDirectory, exeName);
        return File.Exists(besideApp) ? besideApp : "cinder-cli";
    }
}
