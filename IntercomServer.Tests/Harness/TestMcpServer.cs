using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// A real MCP server in the test process, over Streamable HTTP on localhost, as the ChatGPT
/// bridge reaches the house's: its tools are the ones the test gives it, and it answers only a
/// request that carries its token as the <c>Authorization</c> header. The calls it ran are in
/// <see cref="Calls"/>.
/// </summary>
internal sealed class TestMcpServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private TestMcpServer(WebApplication app, string url, string token, ConcurrentQueue<string> calls)
    {
        _app = app;
        Url = url;
        Token = token;
        Calls = calls;
    }

    /// <summary>The server's MCP endpoint.</summary>
    public string Url { get; }

    /// <summary>The <c>Authorization</c> header the server requires, scheme included.</summary>
    public string Token { get; }

    /// <summary>The tools the server ran, by name, in order.</summary>
    public ConcurrentQueue<string> Calls { get; }

    /// <summary>
    /// Starts a server with one tool, <c>turn_on_light</c>, which takes a room and answers that the
    /// light in it is on.
    /// </summary>
    public static Task<TestMcpServer> StartAsync()
    {
        var calls = new ConcurrentQueue<string>();
        var turnOnLight = McpServerTool.Create(
            (string room) =>
            {
                calls.Enqueue("turn_on_light");
                return $"The light in the {room} is on.";
            },
            new McpServerToolCreateOptions { Name = "turn_on_light", Description = "Turn on the light in a room of the house." }
        );

        return FreePort.StartAsync(port => StartAsync(port, turnOnLight, calls));
    }

    private static async Task<TestMcpServer> StartAsync(int port, McpServerTool tool, ConcurrentQueue<string> calls)
    {
        var token = $"Bearer {Guid.NewGuid():N}";

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddMcpServer().WithHttpTransport().WithTools([tool]);

        var app = builder.Build();
        app.Use(
            async (context, next) =>
            {
                if (context.Request.Headers.Authorization != token)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }

                await next(context);
            }
        );
        app.MapMcp("/mcp");

        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return new TestMcpServer(app, $"http://127.0.0.1:{port}/mcp", token, calls);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
