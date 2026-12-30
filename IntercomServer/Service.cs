using IntercomServer.ChatGpt;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomServer;

internal class Service(
    Server server,
    McpToolRegistry mcpToolRegistry,
    VoiceSetup voiceSetup,
    ChatGptConfiguration chatGptConfiguration,
    AudioEndpointResolver audioEndpointResolver
) : IHostedService
{
    private static readonly ILogger Logger = Log.ForContext<Service>();

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await server.Connect();

        if (chatGptConfiguration.IsEnabled)
        {
            try
            {
                Logger.Information(
                    "ChatGPT enabled; devices will stream audio to {Endpoint} "
                        + "(override with AUDIO_HOST if this is not reachable by the devices)",
                    audioEndpointResolver.Endpoint
                );
            }
            catch (Exception ex)
            {
                Logger.Warning(ex, "Could not resolve the audio endpoint; set AUDIO_HOST.");
            }

            // Not waited for: the server does the rest of its work without the voice, and VoiceSetup
            // logs how it went.
            _ = voiceSetup.GetAsync();

            await mcpToolRegistry.InitializeAsync();
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await server.DisposeAsync();
    }
}
