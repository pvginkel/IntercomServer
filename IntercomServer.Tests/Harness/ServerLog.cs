using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Serilog.Events;
using Serilog.Formatting.Display;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// What the servers a test starts log from <see cref="Capture"/> on, until it is disposed: the
/// events logged in the test's flow, which every task and timer its servers start inherits, and
/// those its servers log answering a request (<see cref="TestLogging"/>).
/// </summary>
internal sealed class ServerLog : IDisposable
{
    private static readonly MessageTemplateTextFormatter Formatter = new("{Message:lj}", CultureInfo.InvariantCulture);

    private readonly string _test;
    private readonly ConcurrentQueue<LogEvent> _events = new();

    private ServerLog(string test)
    {
        _test = test;
    }

    public static ServerLog Capture()
    {
        var log = new ServerLog(TestContext.Current.Test!.UniqueID);
        Assert.True(TestLogging.Captured.TryAdd(log._test, log._events), "The test captures its servers' log twice.");
        return log;
    }

    /// <summary>The messages the server's <typeparamref name="T"/> has logged so far, in order, as the test's output shows them.</summary>
    public List<string> Messages<T>() =>
        _events
            .Where(logEvent =>
                logEvent.Properties.TryGetValue("SourceContext", out var source)
                && source is ScalarValue { Value: string name }
                && name == typeof(T).FullName
            )
            .Select(Format)
            .ToList();

    /// <summary>The messages the servers have logged so far at warning level or above, from any of their classes.</summary>
    public List<string> Warnings() =>
        _events.Where(logEvent => logEvent.Level >= LogEventLevel.Warning).Select(Format).ToList();

    /// <summary>Waits until the server's <typeparamref name="T"/> has logged <paramref name="message"/>.</summary>
    public Task LoggedAsync<T>(string message) => LoggedAsync<T>(logged => logged == message, $"'{message}'");

    /// <summary>
    /// Waits until the server's <typeparamref name="T"/> has logged a message
    /// <paramref name="match"/> holds for, which <paramref name="what"/> describes, and returns the first.
    /// </summary>
    public async Task<string> LoggedAsync<T>(Func<string, bool> match, string what)
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            if (Messages<T>().FirstOrDefault(match) is { } logged)
                return logged;

            if (waited.Elapsed > Timeouts.Observe)
                throw new TimeoutException($"Waited {Timeouts.Observe.TotalSeconds:0} s for {typeof(T).Name} to log {what}.");

            await Task.Delay(TimeSpan.FromMilliseconds(10), TestContext.Current.CancellationToken);
        }
    }

    private static string Format(LogEvent logEvent)
    {
        using var writer = new StringWriter();
        Formatter.Format(logEvent, writer);
        return writer.ToString();
    }

    public void Dispose() => TestLogging.Captured.TryRemove(_test, out _);
}
