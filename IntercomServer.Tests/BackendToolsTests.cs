using System.Text.Json.Nodes;
using IntercomServer.ChatGpt;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The backend a Live session delegates to runs the tools: OpenAI's hosted web search, and as
/// function tools the bridge executes, <c>end_conversation</c>, the memory tools and the MCP
/// servers' tools. The MCP tools reach the backend on demand, through one tool search the bridge
/// answers itself: the backend names the servers whose tools it needs, and the bridge hands it
/// their tools. The bridge alone calls an MCP server, with the server's token, and nothing it
/// hands OpenAI carries a server's address or token. These run a real MCP server on localhost;
/// the session needs OpenAI, which the suite does not cover.
/// </summary>
public sealed class BackendToolsTests
{
    [Fact]
    public async Task The_backend_starts_with_the_web_search_end_conversation_the_memory_tools_and_a_tool_search_over_the_MCP_servers()
    {
        await using var mcp = await RegisteredMcpServer.StartAsync();

        var tools = Conversation.BackendTools(mcp.Lease, mcp.Memory).Select(tool => tool.ToJson()).ToList();

        Assert.Equal(
            ["web_search", "function", "function", "function", "function", "function", "tool_search"],
            tools.Select(tool => (string)tool["type"]!)
        );
        Assert.Equal(
            ["end_conversation", "list_memories", "get_memory", "put_memory", "delete_memory"],
            tools.Where(tool => (string)tool["type"]! == "function").Select(tool => (string)tool["name"]!)
        );

        var search = tools[^1];
        Assert.Equal("client", (string)search["execution"]!);
        Assert.Contains($"- {mcp.Name}: The house's lights. Its tools: turn_on_light.", (string)search["description"]!);
        Assert.True(
            JsonNode.DeepEquals(
                JsonNode.Parse(
                    $$"""
                    {
                      "type": "object",
                      "properties": {
                        "servers": {
                          "type": "array",
                          "description": "The integrations whose tools to load.",
                          "items": { "type": "string", "enum": ["{{mcp.Name}}"] }
                        }
                      },
                      "required": ["servers"],
                      "additionalProperties": false
                    }
                    """
                ),
                search["parameters"]
            ),
            search["parameters"]!.ToJsonString()
        );
    }

    [Fact]
    public async Task The_tool_search_hands_the_backend_the_tools_of_the_servers_it_names_and_none_of_a_server_it_does_not_know()
    {
        await using var mcp = await RegisteredMcpServer.StartAsync();

        var found = mcp.Lease.Search($$"""{"servers":["{{mcp.Name}}","garage"]}""");

        Assert.Equal([mcp.Name], found.Servers);
        var tool = Assert.Single(found.Tools).ToJson();
        Assert.Equal(
            ("function", $"{mcp.Name}_turn_on_light", "Turn on the light in a room of the house."),
            ((string)tool["type"]!, (string)tool["name"]!, (string)tool["description"]!)
        );
        Assert.Equal(["room"], tool["parameters"]!["required"]!.AsArray().Select(name => (string)name!));

        Assert.Empty(mcp.Lease.Search("""{"servers":["garage"]}""").Tools);
        Assert.Empty(mcp.Lease.Search("""{"query":"the lights"}""").Tools);
    }

    [Fact]
    public async Task The_bridge_calls_a_server_s_tool_with_its_token_and_hands_OpenAI_neither_its_address_nor_its_token()
    {
        await using var mcp = await RegisteredMcpServer.StartAsync();
        var found = mcp.Lease.Search($$"""{"servers":["{{mcp.Name}}"]}""");

        var output = await mcp.Lease.CallAsync(
            $"{mcp.Name}_turn_on_light",
            """{"room":"keuken"}""",
            TestContext.Current.CancellationToken
        );

        Assert.Equal("The light in the keuken is on.", output);
        Assert.Equal(["turn_on_light"], mcp.Server.Calls);

        string[] sent =
        [
            LiveSession
                .StartMessage(
                    Conversation.SessionOptions(
                        new ChatGptConfiguration(),
                        "marin",
                        16000,
                        new PromptValues("maandag", "Keuken", ""),
                        Conversation.BackendTools(mcp.Lease, mcp.Memory)
                    )
                )
                .ToJsonString(),
            LiveSession.ToolSearchOutputMessage("call_1", found.Tools).ToJsonString(),
        ];
        var address = new Uri(mcp.Server.Url).Authority;
        var token = mcp.Server.Token["Bearer ".Length..];
        Assert.All(sent, message => Assert.DoesNotContain(address, message));
        Assert.All(sent, message => Assert.DoesNotContain(token, message));
    }

    [Fact]
    public async Task A_call_to_a_server_that_cannot_be_reached_is_answered_without_its_address()
    {
        await using var mcp = await RegisteredMcpServer.StartAsync();
        var address = new Uri(mcp.Server.Url).Authority;
        await mcp.StopServerAsync();

        var output = await Conversation.RunToolAsync(
            mcp.Lease,
            mcp.Memory,
            $"{mcp.Name}_turn_on_light",
            """{"room":"keuken"}""",
            TestContext.Current.CancellationToken
        );

        Assert.Equal("The tool failed.", output);
        Assert.DoesNotContain(address, LiveSession.FunctionOutputMessage("call_1", output).ToJsonString());
    }

    [Fact]
    public void Without_an_MCP_server_the_backend_has_no_tool_search()
    {
        var configuration = new ChatGptConfiguration { McpConfigFile = "/nonexistent/mcpservers.json" };
        using var lease = new McpToolRegistry(configuration).Lease();

        var tools = Conversation.BackendTools(lease, new MemoryStore(configuration));

        Assert.DoesNotContain(tools, tool => tool is ClientToolSearch);
    }

    // The registry reads a server's token from the process environment, MCP_TOKEN_<NAME>, so each
    // test names its server apart from the others'.
    private sealed class RegisteredMcpServer : IAsyncDisposable
    {
        private readonly string _directory;
        private readonly string _tokenVariable;

        private RegisteredMcpServer(TestMcpServer server, string name, string directory, string tokenVariable, McpLease lease, MemoryStore memory)
        {
            Server = server;
            Name = name;
            _directory = directory;
            _tokenVariable = tokenVariable;
            Lease = lease;
            Memory = memory;
        }

        public TestMcpServer Server { get; }

        public string Name { get; }

        public McpLease Lease { get; }

        public MemoryStore Memory { get; }

        public static async Task<RegisteredMcpServer> StartAsync()
        {
            var server = await TestMcpServer.StartAsync();
            var name = $"lights-{Guid.NewGuid():N}"[..15];
            var tokenVariable = "MCP_TOKEN_" + name.ToUpperInvariant().Replace('-', '_');
            Environment.SetEnvironmentVariable(tokenVariable, server.Token);

            var directory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
            var configFile = Path.Combine(directory, "mcpservers.json");
            await File.WriteAllTextAsync(
                configFile,
                new JsonObject
                {
                    ["servers"] = new JsonArray(
                        new JsonObject { ["name"] = name, ["url"] = server.Url, ["description"] = "The house's lights" }
                    ),
                }.ToJsonString(),
                TestContext.Current.CancellationToken
            );

            var configuration = new ChatGptConfiguration { McpConfigFile = configFile, DataDirectory = directory };
            var registry = new McpToolRegistry(configuration);
            await registry.InitializeAsync();

            return new RegisteredMcpServer(server, name, directory, tokenVariable, registry.Lease(), new MemoryStore(configuration));
        }

        private bool _serverStopped;

        public async Task StopServerAsync()
        {
            await Server.DisposeAsync();
            _serverStopped = true;
        }

        public async ValueTask DisposeAsync()
        {
            Lease.Dispose();
            if (!_serverStopped)
                await Server.DisposeAsync();
            Environment.SetEnvironmentVariable(_tokenVariable, null);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
