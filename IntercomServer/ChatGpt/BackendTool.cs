using System.Text.Json;
using System.Text.Json.Nodes;

namespace IntercomServer.ChatGpt;

/// <summary>
/// A tool of the backend a Live session delegates to (<c>delegation.responses.tools</c>). A tool
/// carries only what the backend model reads: no MCP server's address or credentials, which stay
/// with the bridge.
/// </summary>
internal abstract record BackendTool
{
    /// <summary>The tool as OpenAI's reference gives it, a new node on each call.</summary>
    public abstract JsonObject ToJson();
}

/// <summary>A function the backend calls and the bridge executes.</summary>
/// <param name="Parameters">A JSON Schema of the function's arguments.</param>
internal sealed record FunctionTool(string Name, string Description, JsonElement Parameters) : BackendTool
{
    private static readonly JsonElement NoParameters = JsonDocument
        .Parse("""{"type":"object","properties":{},"additionalProperties":false}""")
        .RootElement;

    /// <summary>A function that takes no arguments.</summary>
    public FunctionTool(string name, string description)
        : this(name, description, NoParameters) { }

    /// <summary>A function whose arguments' JSON Schema is <paramref name="parameters"/>.</summary>
    public FunctionTool(string name, string description, string parameters)
        : this(name, description, JsonDocument.Parse(parameters).RootElement) { }

    public override JsonObject ToJson() =>
        new()
        {
            ["type"] = "function",
            ["name"] = Name,
            ["description"] = Description,
            ["parameters"] = JsonNode.Parse(Parameters.GetRawText()),
        };
}

/// <summary>OpenAI's hosted web search, which the backend runs itself.</summary>
internal sealed record HostedWebSearch : BackendTool
{
    public override JsonObject ToJson() => new() { ["type"] = "web_search" };
}

/// <summary>
/// A tool search the bridge answers itself: the backend calls it with arguments matching
/// <paramref name="Parameters"/>, a JSON Schema, and the bridge answers with the tools it found,
/// which the backend can call from then on.
/// </summary>
internal sealed record ClientToolSearch(string Description, JsonElement Parameters) : BackendTool
{
    public override JsonObject ToJson() =>
        new()
        {
            ["type"] = "tool_search",
            ["execution"] = "client",
            ["description"] = Description,
            ["parameters"] = JsonNode.Parse(Parameters.GetRawText()),
        };
}
