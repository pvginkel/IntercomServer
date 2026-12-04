using System.Globalization;
using IntercomServer;
using IntercomServer.ChatGpt;
using IntercomServer.Utils;
using Microsoft.Extensions.Logging;
using MQTTnet;
using Serilog;
using Serilog.Extensions.Logging;

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Debug()
    .WriteTo.Console()
    .WriteTo.Debug()
    .CreateLogger();

await Program
    .CreateHostBuilder(Environment.GetEnvironmentVariable)
    .RunConsoleAsync(options => options.SuppressStatusMessages = true);

internal partial class Program
{
    /// <summary>
    /// The server's composition: every registration, with its settings parsed from
    /// <paramref name="env"/>. Production passes the process environment; the test suite passes
    /// each test's own settings, so every test composes the server the way production does.
    /// </summary>
    internal static IHostBuilder CreateHostBuilder(Func<string, string?> env)
    {
        // Returns the contents of the file named by the given environment variable, or the
        // supplied default when the variable is unset (or the file cannot be read). Used for the
        // prompts that can be overridden by pointing an env var at a text file.
        string ResolveFileOrDefault(string fileEnvVar, string @default)
        {
            var file = env(fileEnvVar);
            if (string.IsNullOrEmpty(file))
                return @default;

            try
            {
                return File.ReadAllText(file);
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Could not read {EnvVar} '{File}'; falling back to the default.", fileEnvVar, file);
                return @default;
            }
        }

        // A setting's value, or a stop that names the setting: a value that is not of its form
        // never runs on a default.
        static TimeOnly TimeOfDay(string setting, string value) =>
            TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)
                ? time
                : throw new InvalidOperationException($"{setting} must be a time of day as hours and minutes, such as 08:00, not '{value}'.");

        static int WholeSeconds(string setting, string value) =>
            int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var seconds)
                ? seconds
                : throw new InvalidOperationException($"{setting} must be a whole number of seconds, not '{value}'.");

        static Uri WebSocketAddress(string setting, string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var address) && address.Scheme is "ws" or "wss"
                ? address
                : throw new InvalidOperationException($"{setting} must be a ws:// or wss:// address, not '{value}'.");

        static int WholeMilliseconds(string setting, string value) =>
            int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var milliseconds)
                ? milliseconds
                : throw new InvalidOperationException($"{setting} must be a whole number of milliseconds, not '{value}'.");

        static long Bytes(string setting, string value) =>
            long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var bytes)
                ? bytes
                : throw new InvalidOperationException($"{setting} must be a whole number of bytes, not '{value}'.");

        // Port 0 binds whichever port is free.
        static int Port(string setting, string value) =>
            int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) && port <= 65535
                ? port
                : throw new InvalidOperationException($"{setting} must be a port from 0 to 65535, not '{value}'.");

        static double Number(string setting, string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                ? number
                : throw new InvalidOperationException($"{setting} must be a number, such as 0.5, not '{value}'.");

        static double Lufs(string setting, string value) =>
            double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var loudness)
                ? loudness
                : throw new InvalidOperationException($"{setting} must be a loudness in LUFS, such as -20, not '{value}'.");

        // Fails fast on a fatal misconfiguration (see ChatGptConfiguration.Validate) before the
        // config is registered, so the host never starts in a broken state.
        static ChatGptConfiguration Validated(ChatGptConfiguration configuration)
        {
            configuration.Validate();
            return configuration;
        }

        var webHostConfiguration = new WebHostConfiguration
        {
            Port = env("HTTP_PORT") is { Length: > 0 } httpPort
                ? Port("HTTP_PORT", httpPort)
                : new WebHostConfiguration().Port,
        };

        var signInConfiguration = new SignInConfiguration
        {
            Issuer = env("KEYCLOAK_ISSUER"),
            Audience = env("KEYCLOAK_AUDIENCE") is { Length: > 0 } audience
                ? audience
                : new SignInConfiguration().Audience,
        };
        signInConfiguration.Validate();

        var dataConfiguration = new DataConfiguration
        {
            Directory = env("DATA_DIR") is { Length: > 0 } dataDir
                ? dataDir
                : new DataConfiguration().Directory,
        };

        var trackConfiguration = new TrackConfiguration
        {
            MaxDuration = env("TRACK_MAX_SECONDS") is { Length: > 0 } maxSeconds
                ? TimeSpan.FromSeconds(WholeSeconds("TRACK_MAX_SECONDS", maxSeconds))
                : new TrackConfiguration().MaxDuration,
            MaxBytes = env("TRACK_MAX_BYTES") is { Length: > 0 } maxBytes
                ? Bytes("TRACK_MAX_BYTES", maxBytes)
                : new TrackConfiguration().MaxBytes,
        };
        trackConfiguration.Validate();

        var builder = new HostBuilder()
            // The framework logs through Serilog too, its warnings and errors, and the address the
            // web host listens on. AddSerilog would add a rule of its own letting every level
            // through, which these filters cannot narrow.
            .ConfigureLogging(logging =>
                logging
                    .SetMinimumLevel(LogLevel.Warning)
                    .AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information)
                    .AddProvider(new SerilogLoggerProvider())
            )
            // ConfigureWebHost registers the web host's hosted service, and hosted services start in
            // registration order: the probes are answered from the start, while Service.StartAsync is
            // still dialing the MQTT broker and discovering MCP servers (which can block). The sounds
            // are decoded, and ffprobe found, before Service connects, so nothing plays before they are.
            .ConfigureWebHost(
                web =>
                    web.UseKestrel(kestrel => kestrel.ListenAnyIP(webHostConfiguration.Port))
                        .ConfigureServices(services => services.AddRouting().AddSignIn(signInConfiguration))
                        .Configure(app =>
                            app.UseRouting()
                                .UseAuthentication()
                                .UseAuthorization()
                                .UseEndpoints(endpoints =>
                                {
                                    endpoints.MapHealthEndpoints();
                                    // Every /api route takes a bearer token; a route asks for its role on top.
                                    var api = endpoints.MapGroup("/api").RequireAuthorization();
                                    endpoints.MapAppReleaseEndpoints(api);
                                    api.MapTrackEndpoints();
                                    api.MapDeviceEndpoints();
                                })
                        ),
                // The aspnet image sets ASPNETCORE_HTTP_PORTS. The web host reads no ASPNETCORE_
                // variable, so HTTP_PORT alone decides its port.
                options => options.SuppressEnvironmentConfiguration = true
            );

        return builder.ConfigureServices(
            (context, services) =>
            {
                services.AddHostedService(p => p.GetRequiredService<SoundLibrary>());
                services.AddHostedService(p => p.GetRequiredService<TrackStore>());
                services.AddHostedService<Service>();
                // Hosted services stop in the reverse of this order, so the playbacks end, and the
                // switch publishes their ends, while the server is still connected.
                services.AddHostedService(p => p.GetRequiredService<AmbientSwitch>());
                services.AddHostedService(p => p.GetRequiredService<AmbientPlayer>());
                services.AddHostedService(p => p.GetRequiredService<OccasionalPlayer>());
                services.AddSingleton(
                    new ServerConfiguration
                    {
                        Host = env("MQTT_HOST"),
                        Port = env("MQTT_PORT") is { Length: > 0 } mqttPort ? Port("MQTT_PORT", mqttPort) : null,
                        Username = env("MQTT_USERNAME"),
                        Password = env("MQTT_PASSWORD")
                    }
                );
                var devicesConfiguration = new DevicesConfiguration
                {
                    TopicPrefixes = env("DEVICES_TOPIC_PREFIXES") is { Length: > 0 } topicPrefixes
                        ? topicPrefixes.Split(',', StringSplitOptions.TrimEntries)
                        : new DevicesConfiguration().TopicPrefixes,
                };
                devicesConfiguration.Validate();
                services.AddSingleton(devicesConfiguration);
                var ambientConfiguration = new AmbientConfiguration
                {
                    TopicPrefixes = env("AMBIENT_TOPIC_PREFIXES") is { Length: > 0 } ambientPrefixes
                        ? ambientPrefixes.Split(',', StringSplitOptions.TrimEntries)
                        : new AmbientConfiguration().TopicPrefixes,
                    Loudness = env("AMBIENT_LOUDNESS_LUFS") is { Length: > 0 } loudness
                        ? Lufs("AMBIENT_LOUDNESS_LUFS", loudness)
                        : new AmbientConfiguration().Loudness,
                    Fade = env("AMBIENT_FADE_MS") is { Length: > 0 } fadeMs
                        ? TimeSpan.FromMilliseconds(WholeMilliseconds("AMBIENT_FADE_MS", fadeMs))
                        : new AmbientConfiguration().Fade,
                    Prebuffer = env("AMBIENT_PREBUFFER_MS") is { Length: > 0 } prebufferMs
                        ? TimeSpan.FromMilliseconds(WholeMilliseconds("AMBIENT_PREBUFFER_MS", prebufferMs))
                        : new AmbientConfiguration().Prebuffer,
                    Cap = env("AMBIENT_CAP_SECONDS") is { Length: > 0 } capSeconds
                        ? TimeSpan.FromSeconds(WholeSeconds("AMBIENT_CAP_SECONDS", capSeconds))
                        : new AmbientConfiguration().Cap,
                };
                ambientConfiguration.Validate(devicesConfiguration);
                services.AddSingleton(ambientConfiguration);
                var occasionalConfiguration = new OccasionalConfiguration
                {
                    WindowStart = env("OCCASIONAL_WINDOW_START") is { Length: > 0 } windowStart
                        ? TimeOfDay("OCCASIONAL_WINDOW_START", windowStart)
                        : new OccasionalConfiguration().WindowStart,
                    WindowEnd = env("OCCASIONAL_WINDOW_END") is { Length: > 0 } windowEnd
                        ? TimeOfDay("OCCASIONAL_WINDOW_END", windowEnd)
                        : new OccasionalConfiguration().WindowEnd,
                    ShortestWait = env("OCCASIONAL_WAIT_MIN_SECONDS") is { Length: > 0 } waitMin
                        ? TimeSpan.FromSeconds(WholeSeconds("OCCASIONAL_WAIT_MIN_SECONDS", waitMin))
                        : new OccasionalConfiguration().ShortestWait,
                    LongestWait = env("OCCASIONAL_WAIT_MAX_SECONDS") is { Length: > 0 } waitMax
                        ? TimeSpan.FromSeconds(WholeSeconds("OCCASIONAL_WAIT_MAX_SECONDS", waitMax))
                        : new OccasionalConfiguration().LongestWait,
                    ExcludedDevices = env("OCCASIONAL_EXCLUDED_DEVICES") is { Length: > 0 } excludedDevices
                        ? excludedDevices.Split(',', StringSplitOptions.TrimEntries)
                        : new OccasionalConfiguration().ExcludedDevices,
                    Loudness = env("OCCASIONAL_LOUDNESS_LUFS") is { Length: > 0 } occasionalLoudness
                        ? Lufs("OCCASIONAL_LOUDNESS_LUFS", occasionalLoudness)
                        : new OccasionalConfiguration().Loudness,
                };
                occasionalConfiguration.Validate();
                services.AddSingleton(occasionalConfiguration);
                var doorbellConfiguration = new DoorbellConfiguration
                {
                    ExtraDevices = env("DOORBELL_EXTRA_DEVICES") is { Length: > 0 } extraDevices
                        ? extraDevices.Split(',', StringSplitOptions.TrimEntries)
                        : new DoorbellConfiguration().ExtraDevices,
                };
                doorbellConfiguration.Validate();
                services.AddSingleton(doorbellConfiguration);
                services.AddSingleton(
                    Validated(new ChatGptConfiguration
                    {
                        ApiKey = env("OPENAI_API_KEY"),
                        Model = env("CHATGPT_MODEL") is { Length: > 0 } model
                            ? model
                            : new ChatGptConfiguration().Model,
                        BackendModel = env("CHATGPT_BACKEND_MODEL") is { Length: > 0 } backendModel
                            ? backendModel
                            : new ChatGptConfiguration().BackendModel,
                        Voice = env("CHATGPT_VOICE") is { Length: > 0 } voice
                            ? voice
                            : new ChatGptConfiguration().Voice,
                        Locale = env("CHATGPT_LOCALE"),
                        Instructions = ResolveFileOrDefault(
                            "CHATGPT_INSTRUCTIONS_FILE",
                            new ChatGptConfiguration().Instructions
                        ),
                        BackendInstructions = ResolveFileOrDefault(
                            "CHATGPT_BACKEND_INSTRUCTIONS_FILE",
                            new ChatGptConfiguration().BackendInstructions
                        ),
                        // Required when the feature is enabled; ChatGptConfiguration.Validate enforces it.
                        CloseOutPrompt = ResolveFileOrDefault("CHATGPT_CLOSE_OUT_PROMPT_FILE", ""),
                        CloseOutTimeoutSeconds = env("CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS") is { Length: > 0 } closeOutTimeout
                            ? WholeSeconds("CHATGPT_CLOSE_OUT_TIMEOUT_SECONDS", closeOutTimeout)
                            : new ChatGptConfiguration().CloseOutTimeoutSeconds,
                        StartTimeoutSeconds = env("CHATGPT_START_TIMEOUT_SECONDS") is { Length: > 0 } startTimeout
                            ? WholeSeconds("CHATGPT_START_TIMEOUT_SECONDS", startTimeout)
                            : new ChatGptConfiguration().StartTimeoutSeconds,
                        LiveUrl = env("CHATGPT_LIVE_URL") is { Length: > 0 } liveUrl
                            ? WebSocketAddress("CHATGPT_LIVE_URL", liveUrl)
                            : new ChatGptConfiguration().LiveUrl,
                        McpConfigFile = env("MCP_CONFIG_FILE") is { Length: > 0 } mcpFile
                            ? mcpFile
                            : new ChatGptConfiguration().McpConfigFile,
                        DataDirectory = dataConfiguration.Directory,
                        DebugAudioDirectory = env("CHATGPT_DEBUG_AUDIO_DIR"),
                        MicGateThreshold = env("CHATGPT_MIC_GATE_THRESHOLD") is { Length: > 0 } micGate
                            ? Number("CHATGPT_MIC_GATE_THRESHOLD", micGate)
                            : new ChatGptConfiguration().MicGateThreshold,
                        MicGateAttackMs = env("CHATGPT_MIC_GATE_ATTACK_MS") is { Length: > 0 } micAttack
                            ? WholeMilliseconds("CHATGPT_MIC_GATE_ATTACK_MS", micAttack)
                            : new ChatGptConfiguration().MicGateAttackMs,
                        MicGateHoldMs = env("CHATGPT_MIC_GATE_HOLD_MS") is { Length: > 0 } micHold
                            ? WholeMilliseconds("CHATGPT_MIC_GATE_HOLD_MS", micHold)
                            : new ChatGptConfiguration().MicGateHoldMs,
                        MicGatePrerollMs = env("CHATGPT_MIC_GATE_PREROLL_MS") is { Length: > 0 } micPreroll
                            ? WholeMilliseconds("CHATGPT_MIC_GATE_PREROLL_MS", micPreroll)
                            : new ChatGptConfiguration().MicGatePrerollMs,
                    })
                );
                services.AddSingleton(
                    new AudioServerConfiguration
                    {
                        Port = env("AUDIO_PORT") is { Length: > 0 } audioPort
                            ? Port("AUDIO_PORT", audioPort)
                            : 5004,
                        Host = env("AUDIO_HOST"),
                    }
                );
                services.AddSingleton(dataConfiguration);
                services.AddSingleton<AppReleaseStore>();
                services.AddSingleton(trackConfiguration);
                services.AddSingleton(new AudioProbe("ffprobe"));
                services.AddSingleton<TrackStore>();
                services.AddSingleton<Server>();
                services.AddSingleton<ServerLock>();
                services.AddSingleton<DeviceManager>();
                services.AddSingleton<StateManager>();
                services.AddSingleton<MqttClientFactory>();
                services.AddSingleton<AlarmManager>();
                services.AddSingleton<PlaybackManager>();
                services.AddSingleton<AmbientPlayer>();
                services.AddSingleton<AmbientSwitch>();
                services.AddSingleton<OccasionalPlayer>();
                services.AddSingleton(new AudioDecoder("ffmpeg"));
                services.AddSingleton<SoundLibrary>();
                services.AddSingleton<AudioSender>();
                services.AddSingleton(p => new UdpAudioServer(
                    p.GetRequiredService<AudioServerConfiguration>().Port
                ));
                services.AddSingleton<AudioEndpointResolver>();
                services.AddSingleton<McpToolRegistry>();
                services.AddSingleton<MemoryStore>();
                services.AddSingleton<ConversationCloser>();
                services.AddSingleton<ConversationManager>();
                services.AddSingleton(p => p.GetRequiredService<MqttClientFactory>().CreateMqttClient());
            }
        );
    }
}
