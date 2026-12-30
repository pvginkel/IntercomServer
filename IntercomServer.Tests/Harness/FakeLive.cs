using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// A stand-in for OpenAI's Live API in the test process: a WebSocket server on localhost, which
/// the server's <c>CHATGPT_LIVE_URL</c> points at. It takes each session start the server sends
/// and answers none of it on its own, as OpenAI would if it took a start and never answered it.
/// A test refuses a start (<see cref="FakeLiveStart.RefuseAsync"/>) or leaves it hanging. The
/// starts come in <see cref="NextStartAsync"/>, in the order the server opened them. Beside it stand
/// the voices of the OpenAI account (<see cref="Voices"/>), which the server's
/// <c>CHATGPT_VOICES_URL</c> points at.
/// </summary>
internal sealed class FakeLive : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly ChannelReader<FakeLiveStart> _starts;
    private readonly ConcurrentQueue<FakeLiveStart> _connections;

    private FakeLive(
        WebApplication app,
        string url,
        string voicesUrl,
        FakeVoices voices,
        ChannelReader<FakeLiveStart> starts,
        ConcurrentQueue<FakeLiveStart> connections
    )
    {
        _app = app;
        Url = url;
        VoicesUrl = voicesUrl;
        Voices = voices;
        _starts = starts;
        _connections = connections;
    }

    /// <summary>The stand-in's address, the server's <c>CHATGPT_LIVE_URL</c>.</summary>
    public string Url { get; }

    /// <summary>The address of the account's voices, the server's <c>CHATGPT_VOICES_URL</c>.</summary>
    public string VoicesUrl { get; }

    /// <summary>The voices of the account.</summary>
    public FakeVoices Voices { get; }

    /// <summary>The server's <c>OPENAI_API_KEY</c>, which the voices are answered to alone.</summary>
    public const string ApiKey = "sk-never-sent";

    public static Task<FakeLive> StartAsync() => FreePort.StartAsync(StartAsync);

    private static async Task<FakeLive> StartAsync(int port)
    {
        var starts = Channel.CreateUnbounded<FakeLiveStart>();
        var connections = new ConcurrentQueue<FakeLiveStart>();

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");

        var app = builder.Build();
        app.UseWebSockets();
        var voices = new FakeVoices();
        app.MapGet("/v1/audio/voices", voices.ListAsync);
        app.MapPost("/v1/audio/voices", voices.CreateAsync);
        app.Map(
            "/v1/live/sessions",
            async context =>
            {
                if (!context.WebSockets.IsWebSocketRequest)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                using var socket = await context.WebSockets.AcceptWebSocketAsync();
                var start = new FakeLiveStart(socket);
                connections.Enqueue(start);
                await start.RunAsync(starts.Writer);
            }
        );

        try
        {
            await app.StartAsync();
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return new FakeLive(
            app,
            $"ws://127.0.0.1:{port}/v1/live/sessions",
            $"http://127.0.0.1:{port}/v1/audio/voices",
            voices,
            starts.Reader,
            connections
        );
    }

    /// <summary>The next session start the server sent, which the stand-in has not answered.</summary>
    public Task<FakeLiveStart> NextStartAsync() =>
        Timeouts.NextAsync(_starts, "a session start at the stand-in for OpenAI's Live API");

    public async ValueTask DisposeAsync()
    {
        // A start left hanging would hold the stop until the host's shutdown timeout.
        foreach (var connection in _connections)
            connection.Abort();
        Voices.Release();

        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>One connection the server opened to <see cref="FakeLive"/> to start a session.</summary>
internal sealed class FakeLiveStart
{
    private readonly WebSocket _socket;
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal FakeLiveStart(WebSocket socket)
    {
        _socket = socket;
    }

    /// <summary>The <c>session.start</c> the server sent.</summary>
    public string Message { get; private set; } = "";

    // Takes the session start, hands this connection to the test, then reads until the server
    // closes or drops the connection. Nothing the server sends is answered.
    internal async Task RunAsync(ChannelWriter<FakeLiveStart> starts)
    {
        try
        {
            if (await ReceiveAsync() is not { } message)
                return;

            Message = message;
            await starts.WriteAsync(this);

            while (await ReceiveAsync() != null) { }
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            // The server dropped the connection.
        }
        finally
        {
            _closed.TrySetResult();
        }
    }

    /// <summary>
    /// Refuses the start as OpenAI does, with an error event, while the connection is open: a
    /// connection the server has dropped takes nothing.
    /// </summary>
    public async Task RefuseAsync()
    {
        var error = """{"type":"error","error":{"code":"refused_by_test","message":"The test refused the start."}}""";
        try
        {
            await _socket.SendAsync(Encoding.UTF8.GetBytes(error), WebSocketMessageType.Text, true, CancellationToken.None);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or IOException)
        {
            // The server dropped the connection.
        }
    }

    /// <summary>Waits until the server has closed or dropped the connection.</summary>
    public async Task ClosedAsync()
    {
        try
        {
            await _closed.Task.WaitAsync(Timeouts.Observe, TestContext.Current.CancellationToken);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"Waited {Timeouts.Observe.TotalSeconds:0} s for the server to drop its session start, and it kept it open."
            );
        }
    }

    internal void Abort() => _socket.Abort();

    // One whole message, or null once the server has closed the connection.
    private async Task<string?> ReceiveAsync()
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var received = await _socket.ReceiveAsync(buffer, CancellationToken.None);
            if (received.MessageType == WebSocketMessageType.Close)
                return null;

            message.Write(buffer, 0, received.Count);
            if (received.EndOfMessage)
                return Encoding.UTF8.GetString(message.ToArray());
        }
    }
}
