using System.Net;
using IntercomServer.Utils;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Protocol;
using Serilog.Context;
using Serilog.Extensions.Logging;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// The real server, composed as production composes it (<see cref="Program.CreateHostBuilder"/>),
/// against a broker and a Keycloak realm of its own (<see cref="TestIssuer"/>), with its own ports
/// and data directory. The server reads only the
/// settings the harness gives it, never the process environment, so tests run side by side and
/// nothing set where the suite runs reaches them: ChatGPT is off, as no API key is given. What
/// the server logs goes to the output of the test that started it (<see cref="TestLogging"/>).
/// </summary>
internal sealed class ServerHarness : IAsyncDisposable
{
    private static readonly HttpClient Http = new() { Timeout = Timeouts.Observe };

    private readonly IHost _host;
    private readonly string _logKey;
    private readonly IMqttClient _homeAssistant;
    private readonly List<TestDevice> _devices = [];
    private readonly List<MqttObserver> _observers = [];
    private bool _serverStopped;

    private ServerHarness(
        TestBroker broker,
        TestIssuer issuer,
        IHost host,
        string logKey,
        int httpPort,
        string dataDirectory,
        IMqttClient homeAssistant
    )
    {
        Broker = broker;
        Issuer = issuer;
        _host = host;
        _logKey = logKey;
        HttpPort = httpPort;
        DataDirectory = dataDirectory;
        _homeAssistant = homeAssistant;
    }

    public TestBroker Broker { get; }

    /// <summary>The realm the server takes bearer tokens from, which mints the tests' tokens.</summary>
    public TestIssuer Issuer { get; }

    /// <summary>The port the server's web host bound, on every address.</summary>
    public int HttpPort { get; }

    /// <summary>The server's <c>DATA_DIR</c>, a temporary directory removed with the harness.</summary>
    public string DataDirectory { get; }

    /// <summary>
    /// The server's composed services, for a test that drives a part the wire cannot reach: the
    /// streaming a ChatGPT reply goes through (<see cref="LivePlayback"/>).
    /// </summary>
    public IServiceProvider Services => _host.Services;

    /// <summary>
    /// The endpoint the server points a device's microphone at for a ChatGPT conversation: the
    /// harness's <c>AUDIO_HOST</c>, and the port the server's UDP audio server bound.
    /// </summary>
    public string AudioEndpoint =>
        $"{IPAddress.Loopback}:{Services.GetRequiredService<UdpAudioServer>().LocalEndPoint.Port}";

    /// <summary>
    /// Starts a broker, a realm and the server, and returns once the server reports ready: connected to
    /// the broker and subscribed. <paramref name="settings"/> adds to, or overrides, the
    /// settings the harness gives the server, by their environment variable names.
    /// <paramref name="services"/> replaces registrations of the server's composition, for what
    /// no setting reaches: the FFmpeg the server runs. With <paramref name="awaitReady"/> false
    /// it returns once the server's start has run, ready or not, for a server pointed away from
    /// its broker.
    /// </summary>
    public static async Task<ServerHarness> StartAsync(
        IReadOnlyDictionary<string, string?>? settings = null,
        Action<IServiceCollection>? services = null,
        bool awaitReady = true
    )
    {
        var broker = await TestBroker.StartAsync();
        TestIssuer issuer;
        try
        {
            issuer = await TestIssuer.StartAsync();
        }
        catch
        {
            await broker.DisposeAsync();
            throw;
        }
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;

        try
        {
            return await StartServerAsync(broker, issuer, dataDirectory, settings, services, awaitReady);
        }
        catch
        {
            await broker.DisposeAsync();
            await issuer.DisposeAsync();
            Directory.Delete(dataDirectory, recursive: true);
            throw;
        }
    }

    private static async Task<ServerHarness> StartServerAsync(
        TestBroker broker,
        TestIssuer issuer,
        string dataDirectory,
        IReadOnlyDictionary<string, string?>? settings,
        Action<IServiceCollection>? services,
        bool awaitReady
    )
    {
        var serverSettings = new Dictionary<string, string?>
        {
            ["MQTT_HOST"] = IPAddress.Loopback.ToString(),
            ["MQTT_PORT"] = broker.Port.ToString(),
            // Port 0: the web host and the UDP audio server each bind whichever port is free.
            ["HTTP_PORT"] = "0",
            ["AUDIO_PORT"] = "0",
            ["AUDIO_HOST"] = IPAddress.Loopback.ToString(),
            ["DATA_DIR"] = dataDirectory,
            ["KEYCLOAK_ISSUER"] = issuer.Issuer,
        };
        foreach (var (name, value) in settings ?? new Dictionary<string, string?>())
            serverSettings[name] = value;

        var builder = Program.CreateHostBuilder(name => serverSettings.GetValueOrDefault(name));
        // The one thing no setting reaches: the server's channel to its realm trusts the
        // suite's issuer's certificate.
        builder.ConfigureServices(composition =>
            composition.Configure<JwtBearerOptions>(
                JwtBearerDefaults.AuthenticationScheme,
                options => options.BackchannelHttpHandler = TestIssuer.CreateBackchannel()
            )
        );
        // Kestrel answers a request outside the test's flow, which the log follows elsewhere: what
        // the server logs answering it, and what the framework logs, its unhandled exceptions
        // included, carry the server's key to the test.
        var logKey = TestLogging.RegisterServer();
        builder.ConfigureServices(composition => TagLog(composition, logKey));
        if (services != null)
            builder.ConfigureServices(services);

        IHost host;
        try
        {
            host = builder.Build();
        }
        catch
        {
            TestLogging.UnregisterServer(logKey);
            throw;
        }

        int httpPort;
        try
        {
            using var timeout = new CancellationTokenSource(Timeouts.Observe);
            await host.StartAsync(timeout.Token);

            var address = host.Services.GetRequiredService<IServer>()
                .Features.GetRequiredFeature<IServerAddressesFeature>()
                .Addresses.Single();
            httpPort = new Uri(address).Port;
        }
        catch
        {
            // A start that failed after the web host started leaves it listening.
            await host.StopAsync();
            await ((IAsyncDisposable)host).DisposeAsync();
            TestLogging.UnregisterServer(logKey);
            throw;
        }

        try
        {
            if (awaitReady)
                await WaitUntilReady(httpPort);

            var homeAssistant = await broker.ConnectAsync("home-assistant");

            return new ServerHarness(broker, issuer, host, logKey, httpPort, dataDirectory, homeAssistant);
        }
        catch
        {
            await host.StopAsync();
            await ((IAsyncDisposable)host).DisposeAsync();
            TestLogging.UnregisterServer(logKey);
            throw;
        }
    }

    /// <summary>
    /// Tags with <paramref name="logKey"/> what the server logs answering a request, through
    /// the outermost middleware, and everything the framework logs, through the server's own
    /// Serilog provider, replaced by one whose logger carries the key.
    /// </summary>
    private static void TagLog(IServiceCollection composition, string logKey)
    {
        composition.AddSingleton<IStartupFilter>(new LogKeyStartupFilter(logKey));

        composition.Remove(
            composition.Single(registration =>
                registration.ServiceType == typeof(ILoggerProvider)
                && registration.ImplementationInstance is SerilogLoggerProvider
            )
        );
        composition.AddSingleton<ILoggerProvider>(
            new SerilogLoggerProvider(Serilog.Log.Logger.ForContext(TestLogging.ServerProperty, logKey))
        );
    }

    private sealed class LogKeyStartupFilter(string logKey) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) =>
            app =>
            {
                app.Use(
                    async (context, request) =>
                    {
                        using (LogContext.PushProperty(TestLogging.ServerProperty, logKey))
                            await request(context);
                    }
                );
                next(app);
            };
    }

    /// <summary>Connects a device under <paramref name="prefix"/>; it publishes nothing until the test says so.</summary>
    public async Task<TestDevice> AddDeviceAsync(
        string deviceId,
        string prefix = TestDevice.IntercomPrefix
    )
    {
        var device = await TestDevice.ConnectAsync(Broker, prefix, deviceId);
        _devices.Add(device);
        return device;
    }

    /// <summary>
    /// Publishes as Home Assistant does, at QoS 1, so the server receives it after everything
    /// published before it (see <see cref="TestDevice.PublishAsync"/>), and, with
    /// <paramref name="retain"/>, retained, as a switch set to retain its commands does.
    /// </summary>
    public async Task PublishAsync(string topic, string payload, bool retain = false)
    {
        var message = new MqttApplicationMessageBuilder()
            .WithTopic(topic)
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithRetainFlag(retain)
            .Build();

        using var timeout = new CancellationTokenSource(Timeouts.Observe);
        await _homeAssistant.PublishAsync(message, timeout.Token);
    }

    /// <summary>
    /// Subscribes, as Home Assistant does, to <paramref name="topicFilters"/>, and records what
    /// arrives there from now on, the messages the broker retains first.
    /// </summary>
    public async Task<MqttObserver> ObserveAsync(params string[] topicFilters)
    {
        var observer = await MqttObserver.SubscribeAsync(Broker, topicFilters);
        _observers.Add(observer);
        return observer;
    }

    /// <summary>The message the broker retains on <paramref name="topic"/>, as a new subscription receives it.</summary>
    public async Task<ObservedMessage> RetainedAsync(string topic)
    {
        await using var observer = await MqttObserver.SubscribeAsync(Broker, topic);
        var message = await observer.NextAsync();
        Assert.True(message.Retained, $"The broker retains nothing on {topic}.");
        return message;
    }

    public Task RingDoorbellAsync() => PublishAsync("intercom/server/set/ring_doorbell", "true");

    // A command topic the server neither reads nor publishes on.
    private const string MarkerSubtopic = "set/test_marker";

    /// <summary>
    /// Asserts the server sent <paramref name="device"/> no command, beyond what the test took
    /// from it, before a message the test has since received from the server: a marker published
    /// to the device now is its next command. The broker queues the messages to a client in the
    /// order it handles them, and it handles the server's in the order the server sends them.
    /// </summary>
    public async Task AssertSentNoCommandAsync(TestDevice device)
    {
        await PublishAsync($"{device.Prefix}/{device.DeviceId}/{MarkerSubtopic}", "marker");

        var command = await device.NextCommandAsync();
        Assert.True(
            command.Subtopic == MarkerSubtopic,
            $"Device {device.DeviceId} was sent {command.Subtopic} {command.Payload}."
        );
    }

    /// <summary>
    /// Stops the server as a pod's stop does, and returns once it has stopped. The broker, the
    /// realm and the devices stay up until the harness is disposed.
    /// </summary>
    public async Task StopServerAsync()
    {
        _serverStopped = true;
        await _host.StopAsync();
    }

    /// <summary>Asks the server's health endpoint, as Kubernetes' probes do.</summary>
    public async Task<(HttpStatusCode Status, string Body)> GetHealthAsync(string path)
    {
        using var response = await Http.GetAsync($"http://{IPAddress.Loopback}:{HttpPort}{path}");
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>Sends <paramref name="request"/> to the server's web host, its URI a path such as <c>/api/…</c>.</summary>
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request)
    {
        request.RequestUri = new Uri($"http://{IPAddress.Loopback}:{HttpPort}{request.RequestUri}");
        return await Http.SendAsync(request);
    }

    private static async Task WaitUntilReady(int httpPort)
    {
        using var timeout = new CancellationTokenSource(Timeouts.Observe);
        var url = $"http://{IPAddress.Loopback}:{httpPort}/readyz";

        try
        {
            while (true)
            {
                using (var response = await Http.GetAsync(url, timeout.Token))
                {
                    if (response.StatusCode == HttpStatusCode.OK)
                        return;
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"Waited {Timeouts.Observe.TotalSeconds:0} s for the server to report ready on {url}."
            );
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var device in _devices)
            await device.DisposeAsync();
        foreach (var observer in _observers)
            await observer.DisposeAsync();

        await _homeAssistant.DisconnectAsync();
        _homeAssistant.Dispose();

        if (!_serverStopped)
            await _host.StopAsync();
        await ((IAsyncDisposable)_host).DisposeAsync();

        await Broker.DisposeAsync();
        await Issuer.DisposeAsync();

        TestLogging.UnregisterServer(_logKey);
        Directory.Delete(DataDirectory, recursive: true);
    }
}
