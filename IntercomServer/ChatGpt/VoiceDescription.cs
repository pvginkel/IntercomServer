using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IntercomServer.ChatGpt;

/// <summary>
/// A voice OpenAI creates from a description, as the file <c>CHATGPT_VOICE_FILE</c> names has it.
/// <see cref="VoiceSetup"/> creates it.
/// </summary>
/// <param name="Name">What the voice is called in the OpenAI account.</param>
/// <param name="Prompt">The voice described in words, its accent included.</param>
/// <param name="ScriptHint">A few sentences the voice is modelled on, in the language it speaks.</param>
internal sealed record VoiceDescription(string Name, string Prompt, string ScriptHint)
{
    private static readonly JsonSerializerOptions JsonOptions =
        new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
        };

    /// <summary>
    /// The voice's name in the OpenAI account: <see cref="Name"/> and a fingerprint of the
    /// description, so a changed description is a voice of its own.
    /// </summary>
    public string AccountName { get; } =
        $"{Name} {Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{Prompt}\0{ScriptHint}")))[..8]}";

    /// <summary>
    /// Reads a description from <paramref name="json"/>, an object of <c>name</c>, <c>prompt</c> and
    /// <c>script_hint</c>. Throws a <see cref="JsonException"/> when it is anything else.
    /// </summary>
    public static VoiceDescription Parse(string json)
    {
        var description =
            JsonSerializer.Deserialize<VoiceDescription>(json, JsonOptions)
            ?? throw new JsonException("The voice's description is null.");

        if (
            string.IsNullOrWhiteSpace(description.Name)
            || string.IsNullOrWhiteSpace(description.Prompt)
            || string.IsNullOrWhiteSpace(description.ScriptHint)
        )
            throw new JsonException("The voice's name, prompt and script_hint must not be empty.");

        return description;
    }
}
