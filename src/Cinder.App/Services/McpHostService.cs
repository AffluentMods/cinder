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
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string? _sessionPath;
    private volatile McpLocalHttpServer? _http;
    private volatile bool _disposed;

    public bool IsRunning => _http?.IsRunning == true;
    public int Port => _http?.Port ?? 47821;
    public string? EndpointUrl => _http?.EndpointUrl;
    public string? LastError { get; private set; }

    public event Action? StateChanged;

    public McpHostService(CinderToolRegistry registry, WorkspaceTelemetryBus telemetry, string? sessionPath = null)
    {
        _sessionPath = sessionPath;
        _telemetry = telemetry ?? throw new ArgumentNullException(nameof(telemetry));
        _mcp = new McpServer(registry, telemetry);
    }

    /// <summary>
    /// Brings the server in line with the settings. Calls are taken one at a time: two saves in
    /// quick succession used to be able to start two servers and lose track of one.
    /// </summary>
    public async Task ApplySettingsAsync(CinderSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var port = Math.Clamp(settings.McpPort, 1024, 65535);
            if (_disposed || (settings.McpEnabled && _http is { IsRunning: true } running && running.Port == port))
            {
                return;
            }
            await StopCoreAsync().ConfigureAwait(false);
            if (settings.McpEnabled)
            {
                Start(port);
            }
        }
        finally
        {
            _gate.Release();
        }
        StateChanged?.Invoke();
    }

    private void Start(int port)
    {
        var server = new McpLocalHttpServer(_mcp, port);
        try
        {
            server.Start();
            McpSessionInfo.Write(new McpSessionInfo(
                server.Port,
                server.EndpointUrl,
                server.BearerToken,
                Environment.ProcessId,
                DateTimeOffset.UtcNow), _sessionPath);
            _http = server;
            _telemetry.Record("APP", "mcp.start", $"MCP server listening on {server.EndpointUrl}");
        }
        catch (Exception ex)
        {
            // Without the session file nothing can connect, so a server that could not write it
            // is not left running unseen.
            _ = server.DisposeAsync().AsTask();
            LastError = $"MCP server could not start on 127.0.0.1:{port}: {ex.Message}";
            Serilog.Log.Warning(ex, "MCP local HTTP server failed to start on port {Port}", port);
            _telemetry.Record("APP", "mcp.error", LastError);
        }
    }

    private async Task StopCoreAsync()
    {
        LastError = null;
        if (_http is { } server)
        {
            _http = null;
            McpSessionInfo.TryDelete(server.BearerToken, _sessionPath);
            await server.DisposeAsync().ConfigureAwait(false);
            _telemetry.Record("APP", "mcp.stop", "MCP server stopped");
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
        StateChanged?.Invoke();
    }

    public async ValueTask DisposeAsync()
    {
        _disposed = true;
        await StopAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Builds a ready-to-paste MCP client configuration snippet (Claude Desktop, Cursor, etc.)
    /// pointing at <c>Cinder.Cli mcp --attach</c>. Contains no secrets: the attach proxy reads
    /// the ephemeral session token from <c>mcp-session.json</c> at runtime.
    /// </summary>
    public static string BuildClientConfigSnippet()
    {
        var (command, args) = FindCli(Environment.GetEnvironmentVariable("APPIMAGE"));
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["cinder"] = new
                {
                    command,
                    args,
                },
            },
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }

    /// <param name="appImage">
    /// Set by the AppImage runtime to the file that was started. The programs inside it are
    /// mounted in a folder that is gone when Cinder closes, so the file itself is named instead.
    /// </param>
    internal static (string Command, string[] Args) FindCli(string? appImage)
    {
        if (!string.IsNullOrEmpty(appImage))
        {
            return (appImage, ["cinder-cli", "mcp", "--attach"]);
        }
        var exeName = OperatingSystem.IsWindows() ? "cinder-cli.exe" : "cinder-cli";
        var besideApp = Path.Combine(AppContext.BaseDirectory, exeName);
        return (File.Exists(besideApp) ? besideApp : "cinder-cli", ["mcp", "--attach"]);
    }
}
