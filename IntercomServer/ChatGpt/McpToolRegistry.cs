using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// Discovers the tools exposed by the configured remote (HTTP/SSE) MCP servers and exposes
/// them to the backend of the OpenAI Live session as function tools. Tool calls coming back from
/// the model are executed here against the owning MCP server — the servers themselves are never
/// exposed to OpenAI or the public internet.
///
/// Tools are loaded <b>on demand</b> to keep the backend's context small: rather than handing
/// the model every tool up front (hundreds, once a few servers are configured), the servers are
/// exposed through one tool search the bridge answers itself (<see cref="GetToolSearch"/>). The
/// backend names the servers whose tools it needs, and <see cref="Search"/> hands it their tools.
/// This trades one extra round-trip for a dramatically smaller baseline tool set.
///
/// Tools are discovered once at startup (each discovery connection is closed immediately).
/// Execution connections are opened lazily and kept alive only while at least one conversation
/// holds a lease (see <see cref="Lease"/>); when the last lease is disposed they are closed. A
/// conversation keeps its lease until it is disposed — through its close-out turn — so the servers
/// stay reachable for that final turn (e.g. to send a message the user asked for just before
/// hanging up). This avoids a long-lived idle SSE session, which servers and proxies drop (a later
/// call would otherwise fail with "No active SSE connection for session …"), while still sharing
/// one connection across overlapping conversations.
///
/// To add a new MCP server, drop an entry in the JSON config file (see docs/CHATGPT_MCP.md).
/// No code changes are required.
/// </summary>
internal sealed class McpToolRegistry(ChatGptConfiguration configuration)
{
    private static readonly ILogger Logger = Log.ForContext<McpToolRegistry>();

    private static readonly JsonSerializerOptions JsonOptions =
        new() { PropertyNameCaseInsensitive = true };

    // Keyed by the namespaced function name (<server>_<tool>); used to execute a model tool call.
    private readonly Dictionary<string, RegisteredTool> _tools = new();

    // Per-server view used for on-demand loading: what the server is for and its tools. Populated
    // once at startup; read-only thereafter.
    private readonly List<ServerEntry> _servers = new();
    private readonly Dictionary<string, ServerEntry> _serversByName = new();

    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task<McpClient>> _connections = new();
    private int _leaseCount;

    private sealed record RegisteredTool(
        McpServerConfig Server,
        string ToolName,
        string Description,
        JsonElement Parameters
    );

    private sealed record ServerEntry(string Name, string Summary, List<RegisteredTool> Tools);

    public async Task InitializeAsync()
    {
        var path = configuration.McpConfigFile;

        if (!File.Exists(path))
        {
            Logger.Information(
                "No MCP configuration file at {Path}; ChatGPT will run without MCP tools.",
                path
            );
            return;
        }

        McpServersConfig? config;
        try
        {
            await using var stream = File.OpenRead(path);
            config = await JsonSerializer.DeserializeAsync<McpServersConfig>(stream, JsonOptions);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to read MCP configuration file {Path}", path);
            return;
        }

        var servers = config?.Servers ?? [];
        foreach (var server in servers)
        {
            try
            {
                await DiscoverServerAsync(server);
            }
            catch (Exception ex)
            {
                Logger.Error(ex, "Failed to connect to MCP server {Server}", server.Name);
            }
        }

        Logger.Information(
            "Registered {Tools} MCP tool(s) across {Servers} server(s); {Searchable} of them found "
                + "through the tool search.",
            _tools.Count,
            servers.Count,
            _servers.Count
        );
    }

    /// <summary>Discovers a server's tools over a short-lived connection, then closes it.</summary>
    private async Task DiscoverServerAsync(McpServerConfig server)
    {
        if (string.IsNullOrWhiteSpace(server.Name) || string.IsNullOrWhiteSpace(server.Url))
        {
            Logger.Warning("Skipping MCP server entry with a missing name or url.");
            return;
        }

        await using var client = await ConnectAsync(server, CancellationToken.None);

        var serverTools = new List<RegisteredTool>();
        foreach (var tool in await client.ListToolsAsync())
        {
            var functionName = MakeFunctionName(server.Name, tool.Name);

            var registered = new RegisteredTool(
                server,
                tool.Name,
                tool.Description,
                tool.JsonSchema.Clone()
            );

            if (!_tools.TryAdd(functionName, registered))
            {
                Logger.Warning("Duplicate tool name {Function}; skipping.", functionName);
                continue;
            }

            serverTools.Add(registered);

            Logger.Information(
                "Registered MCP tool {Function} ({Server} -> {Tool})",
                functionName,
                server.Name,
                tool.Name
            );
        }

        if (serverTools.Count == 0)
        {
            Logger.Information("MCP server {Server} exposed no tools; the tool search leaves it out.", server.Name);
            return;
        }

        var entry = new ServerEntry(server.Name, BuildSummary(server, serverTools), serverTools);
        if (!_serversByName.TryAdd(server.Name, entry))
        {
            Logger.Warning("Duplicate MCP server name {Server}; the tool search leaves it out.", server.Name);
            return;
        }

        _servers.Add(entry);
    }

    // What the tool search tells the model about a server. A per-server description in the config
    // makes routing far more reliable than the bare name; when it is absent we fall back to the name
    // itself. We also list the server's tool names so the model can route on the concrete
    // capabilities, not just the prose summary. Only the names are listed — not their schemas, whose
    // token cost is exactly what on-demand loading exists to defer.
    private static string BuildSummary(McpServerConfig server, IReadOnlyList<RegisteredTool> tools)
    {
        var what = string.IsNullOrWhiteSpace(server.Description)
            ? $"the '{server.Name}' integration"
            : server.Description!.Trim();

        var names = string.Join(", ", tools.Select(t => t.ToolName));

        return $"- {server.Name}: {what}. Its tools: {names}.";
    }

    /// <summary>
    /// Acquires a lease on the MCP servers. While at least one lease is held the shared execution
    /// connections are kept open; disposing the last lease closes them. Each conversation holds a
    /// lease for its whole lifetime — through its close-out turn — and disposes it when disposed.
    /// </summary>
    public McpLease Lease()
    {
        lock (_gate)
        {
            _leaseCount++;
        }

        return new McpLease(this);
    }

    // Releases a lease (called by McpLease.Dispose). When the last lease is released, all open
    // execution connections are closed.
    internal void ReleaseLease()
    {
        Task<McpClient>[]? toDispose = null;

        lock (_gate)
        {
            if (_leaseCount > 0)
                _leaseCount--;

            if (_leaseCount == 0 && _connections.Count > 0)
            {
                toDispose = [.. _connections.Values];
                _connections.Clear();
            }
        }

        if (toDispose != null)
            _ = DisposeAsync(toDispose);
    }

    /// <summary>
    /// The tool search over the servers, always among the backend's tools, or null when no server
    /// has tools. The backend calls it with the names of the servers whose tools it needs, and
    /// <see cref="Search"/> answers it.
    /// </summary>
    internal ClientToolSearch? GetToolSearch()
    {
        if (_servers.Count == 0)
            return null;

        var description =
            "Loads the tools of the house's integrations. You must load an integration's tools before "
            + "you can call any of them; they stay loaded for the rest of the conversation. The "
            + "integrations:\n"
            + string.Join("\n", _servers.Select(entry => entry.Summary));

        var parameters = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["servers"] = new JsonObject
                {
                    ["type"] = "array",
                    ["description"] = "The integrations whose tools to load.",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "string",
                        ["enum"] = new JsonArray([.. _servers.Select(entry => JsonValue.Create(entry.Name))]),
                    },
                },
            },
            ["required"] = new JsonArray("servers"),
            ["additionalProperties"] = false,
        };

        return new ClientToolSearch(description, JsonSerializer.SerializeToElement(parameters));
    }

    /// <summary>
    /// Answers a call of the tool search, its <paramref name="argumentsJson"/> a JSON object: the
    /// servers it names that the registry knows, and their tools as function tools.
    /// </summary>
    internal McpSearchResult Search(string argumentsJson)
    {
        var found = NamedServers(argumentsJson).Where(_serversByName.ContainsKey).Distinct().ToList();

        return new McpSearchResult(
            found,
            [
                .. found.SelectMany(name =>
                    _serversByName[name]
                        .Tools.Select(registered => new FunctionTool(
                            MakeFunctionName(registered.Server.Name, registered.ToolName),
                            registered.Description,
                            registered.Parameters
                        ))
                ),
            ]
        );
    }

    private static IEnumerable<string> NamedServers(string argumentsJson)
    {
        try
        {
            using var document = JsonDocument.Parse(argumentsJson);
            if (
                document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("servers", out var servers)
                || servers.ValueKind != JsonValueKind.Array
            )
                return [];

            return
            [
                .. servers
                    .EnumerateArray()
                    .Where(server => server.ValueKind == JsonValueKind.String)
                    .Select(server => server.GetString()!),
            ];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Invokes a registered MCP tool and returns its textual output.</summary>
    internal async Task<string> CallAsync(
        string functionName,
        string argumentsJson,
        CancellationToken cancellationToken
    )
    {
        if (!_tools.TryGetValue(functionName, out var registered))
            return $"Error: unknown tool '{functionName}'.";

        Dictionary<string, object?>? arguments = null;
        if (!string.IsNullOrWhiteSpace(argumentsJson))
        {
            arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(
                argumentsJson,
                JsonOptions
            );
        }

        var client = await GetConnectionAsync(registered.Server);

        var result = await client.CallToolAsync(
            registered.ToolName,
            arguments,
            cancellationToken: cancellationToken
        );

        var text = new StringBuilder();
        foreach (var block in result.Content)
        {
            if (block is TextContentBlock textBlock)
                text.AppendLine(textBlock.Text);
        }

        var output = text.ToString().Trim();
        if (output.Length == 0)
            output = result.IsError == true ? "The tool reported an error." : "(no output)";

        return output;
    }

    /// <summary>Returns the shared connection for a server, opening it on first use.</summary>
    private Task<McpClient> GetConnectionAsync(McpServerConfig server)
    {
        lock (_gate)
        {
            if (_connections.TryGetValue(server.Name, out var existing))
                return existing;

            // Not tied to a single conversation's token: the connection is shared.
            var task = ConnectTrackedAsync(server);
            _connections[server.Name] = task;
            return task;
        }
    }

    private async Task<McpClient> ConnectTrackedAsync(McpServerConfig server)
    {
        try
        {
            return await ConnectAsync(server, CancellationToken.None);
        }
        catch
        {
            // Don't leave a faulted connection cached; a later call should retry.
            lock (_gate)
            {
                _connections.Remove(server.Name);
            }
            throw;
        }
    }

    private static async Task<McpClient> ConnectAsync(
        McpServerConfig server,
        CancellationToken cancellationToken
    )
    {
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Name = server.Name,
                Endpoint = new Uri(server.Url),
                AdditionalHeaders = ResolveHeaders(server.Name),
            }
        );

        return await McpClient.CreateAsync(transport, cancellationToken: cancellationToken);
    }

    /// <summary>
    /// Resolves the HTTP headers for a server from the environment. Auth is not stored in the
    /// config file: for a server named <c>foo-bar</c> the app reads <c>MCP_TOKEN_FOO_BAR</c>
    /// (name uppercased, <c>-</c> → <c>_</c>) and, when set, sends its value verbatim — scheme
    /// included, e.g. <c>Bearer abc…</c> — as the <c>Authorization</c> header. When the variable
    /// is unset the server is left unauthenticated.
    /// </summary>
    private static Dictionary<string, string>? ResolveHeaders(string serverName)
    {
        var envName = "MCP_TOKEN_" + serverName.ToUpperInvariant().Replace('-', '_');
        var token = Environment.GetEnvironmentVariable(envName);

        return string.IsNullOrEmpty(token)
            ? null
            : new Dictionary<string, string> { ["Authorization"] = token };
    }

    private static async Task DisposeAsync(IEnumerable<Task<McpClient>> connections)
    {
        foreach (var connection in connections)
        {
            try
            {
                var client = await connection;
                await client.DisposeAsync();
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static string MakeFunctionName(string server, string tool)
    {
        var sanitized = new string(
            $"{server}_{tool}"
                .Select(c => char.IsLetterOrDigit(c) || c is '_' or '-' ? c : '_')
                .ToArray()
        );

        return sanitized.Length <= 64 ? sanitized : sanitized[..64];
    }
}

/// <summary>
/// A conversation's handle to the MCP servers, and the only way it reaches them. Holding the
/// lease keeps the shared execution connections open; disposing it releases the conversation's
/// hold, and once the last lease is gone the connections are closed. The lease travels with its
/// <see cref="Conversation"/> and is disposed only when the conversation is disposed — after its
/// close-out turn — so MCP tools remain callable during that final turn.
/// </summary>
internal sealed class McpLease(McpToolRegistry registry) : IDisposable
{
    private int _disposed;

    /// <summary>The tool search over the servers, or null when no server has tools.</summary>
    public ClientToolSearch? GetToolSearch() => registry.GetToolSearch();

    /// <summary>Answers a call of the tool search: the servers it names and their tools.</summary>
    public McpSearchResult Search(string argumentsJson) => registry.Search(argumentsJson);

    /// <summary>Invokes a registered MCP tool and returns its textual output.</summary>
    public Task<string> CallAsync(
        string functionName,
        string argumentsJson,
        CancellationToken cancellationToken
    ) => registry.CallAsync(functionName, argumentsJson, cancellationToken);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        registry.ReleaseLease();
    }
}

/// <summary>What the tool search found: the servers it was asked for, and their tools.</summary>
internal sealed record McpSearchResult(IReadOnlyList<string> Servers, IReadOnlyList<FunctionTool> Tools);

internal sealed class McpServersConfig
{
    public List<McpServerConfig> Servers { get; set; } = [];
}

internal sealed class McpServerConfig
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>
    /// Optional human description of what this server is for (e.g. "Google Workspace: Gmail,
    /// Calendar, Drive"). Surfaced to the model in the tool search so it can decide when to load
    /// the server. Strongly recommended for large servers.
    /// </summary>
    public string? Description { get; set; }
}
