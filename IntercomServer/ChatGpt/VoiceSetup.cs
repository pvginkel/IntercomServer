using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Serilog;

namespace IntercomServer.ChatGpt;

/// <summary>
/// The voice the conversations speak with. Where the settings describe one
/// (<see cref="ChatGptConfiguration.VoiceDescription"/>), it is looked up by its name in the API
/// key's OpenAI account and created there when the account does not have it; otherwise it is
/// <see cref="ChatGptConfiguration.Voice"/>. The server asks for it at its start, since OpenAI takes
/// some 20 s to create one, longer than a conversation's start may take. A setup that failed is
/// logged and runs again for the next conversation.
/// </summary>
internal sealed class VoiceSetup(ChatGptConfiguration configuration) : IDisposable
{
    /// <summary>OpenAI's address of an account's voices, which <see cref="ChatGptConfiguration.VoicesUrl"/> defaults to.</summary>
    public static readonly Uri Endpoint = new("https://api.openai.com/v1/audio/voices");

    private static readonly ILogger Logger = Log.ForContext<VoiceSetup>();

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(2) };
    private readonly Lock _gate = new();
    private Task<string>? _voice;

    /// <summary>
    /// The voice's name or id, once it is there. The setup is shared and runs on when a caller stops
    /// waiting for it.
    /// </summary>
    public Task<string> GetAsync()
    {
        if (configuration.VoiceDescription is not { } description)
            return Task.FromResult(configuration.Voice);

        lock (_gate)
        {
            if (_voice is null or { IsFaulted: true })
                _voice = SetUpAsync(description);
            return _voice;
        }
    }

    public void Dispose() => _http.Dispose();

    private async Task<string> SetUpAsync(VoiceDescription description)
    {
        try
        {
            if (await FindAsync(description) is { } found)
            {
                Logger.Information("ChatGPT speaks with the voice {Name}, {Voice}.", description.AccountName, found);
                return found;
            }

            Logger.Information("Creating the voice {Name} in the OpenAI account.", description.AccountName);
            var created = await CreateAsync(description);
            Logger.Information(
                "ChatGPT speaks with the voice {Name}, {Voice}, just created.",
                description.AccountName,
                created
            );
            return created;
        }
        catch (Exception ex)
        {
            Logger.Error(
                ex,
                "Could not set up the voice {Name}; the next conversation tries again.",
                description.AccountName
            );
            throw new InvalidOperationException($"The voice {description.AccountName} could not be set up.", ex);
        }
    }

    private async Task<string?> FindAsync(VoiceDescription description)
    {
        var query = "?limit=100";
        while (true)
        {
            using var page = await SendAsync(HttpMethod.Get, query, null);
            foreach (var voice in page.RootElement.GetProperty("data").EnumerateArray())
                if (voice.GetProperty("name").GetString() == description.AccountName)
                    return voice.GetProperty("id").GetString()!;

            if (!page.RootElement.GetProperty("has_more").GetBoolean())
                return null;

            query = $"?limit=100&after={page.RootElement.GetProperty("last_id").GetString()}";
        }
    }

    private async Task<string> CreateAsync(VoiceDescription description)
    {
        using var created = await SendAsync(
            HttpMethod.Post,
            "",
            new JsonObject
            {
                ["type"] = "prompt",
                ["model"] = "auto",
                ["name"] = description.AccountName,
                ["prompt"] = description.Prompt,
                ["script_hint"] = description.ScriptHint,
            }
        );
        return created.RootElement.GetProperty("id").GetString()!;
    }

    private async Task<JsonDocument> SendAsync(HttpMethod method, string query, JsonObject? body)
    {
        using var request = new HttpRequestMessage(method, new Uri(configuration.VoicesUrl, query));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", configuration.ApiKey);
        if (body != null)
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

        using var response = await _http.SendAsync(request);
        var answer = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException(
                $"OpenAI answered {(int)response.StatusCode} to a {method} of the account's voices: {answer}"
            );

        return JsonDocument.Parse(answer);
    }
}
