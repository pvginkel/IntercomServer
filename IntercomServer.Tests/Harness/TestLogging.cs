using System.Collections.Concurrent;
using IntercomServer.Tests.Harness;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Formatting.Display;

[assembly: AssemblyFixture(typeof(TestLogging))]

namespace IntercomServer.Tests.Harness;

/// <summary>
/// Sends the server's log to the output of the test that started it, so a red test shows what
/// its server did. The server's classes each take a logger from <see cref="Log.Logger"/> once,
/// when the class is first used, so it is set here, before any test runs.
/// </summary>
public sealed class TestLogging
{
    /// <summary>
    /// The property, the key <see cref="RegisterServer"/> gave it, that tags an event a server
    /// the harness started logged outside its test's flow (<see cref="ServerHarness"/>).
    /// </summary>
    internal const string ServerProperty = "TestServer";

    /// <summary>
    /// By the unique id of a test that captures its servers' log (<see cref="ServerLog"/>), the
    /// events its servers logged since.
    /// </summary>
    internal static readonly ConcurrentDictionary<string, ConcurrentQueue<LogEvent>> Captured = new();

    /// <summary>By the key of a server the harness started, the test that started it.</summary>
    private static readonly ConcurrentDictionary<string, ServerOwner> Servers = new();

    public TestLogging()
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .Enrich.FromLogContext()
            .WriteTo.Sink(new TestOutputSink())
            .CreateLogger();
    }

    /// <summary>
    /// Gives a server the current test starts a key: an event tagged with it under
    /// <see cref="ServerProperty"/> goes to this test, wherever it was logged.
    /// </summary>
    internal static string RegisterServer()
    {
        var key = Guid.NewGuid().ToString("N");
        Servers[key] = new ServerOwner(TestContext.Current.Test?.UniqueID, TestContext.Current.TestOutputHelper);
        return key;
    }

    /// <summary>Forgets a server's key, once the server is gone.</summary>
    internal static void UnregisterServer(string key) => Servers.TryRemove(key, out _);

    private sealed record ServerOwner(string? Test, ITestOutputHelper? Output);

    // TestContext.Current follows the test's async flow, which every task and timer the server
    // starts inherits. Kestrel answers a request outside it, so an event tagged with a server's
    // key goes to the test that started that server, and only an untagged one to the test whose
    // flow logged it. An event after its test ended finds no output helper, or one that throws;
    // Serilog keeps a sink's exception away from the code that logged.
    private sealed class TestOutputSink : ILogEventSink
    {
        private readonly MessageTemplateTextFormatter _formatter =
            new("{Timestamp:HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}");

        public void Emit(LogEvent logEvent)
        {
            var owner = OwnerOf(logEvent);

            if (owner.Test is { } test && Captured.TryGetValue(test, out var captured))
                captured.Enqueue(logEvent);

            if (owner.Output == null)
                return;

            using var writer = new StringWriter();
            _formatter.Format(logEvent, writer);
            owner.Output.Write(writer.ToString());
        }

        private static ServerOwner OwnerOf(LogEvent logEvent) =>
            logEvent.Properties.TryGetValue(ServerProperty, out var server)
            && server is ScalarValue { Value: string key }
            && Servers.TryGetValue(key, out var owner)
                ? owner
                : new ServerOwner(TestContext.Current.Test?.UniqueID, TestContext.Current.TestOutputHelper);
    }
}
