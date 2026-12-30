using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// The voices of the OpenAI account <see cref="FakeLive"/> stands in for: listed a page of two at a
/// time, as OpenAI lists a page of its own size, and created on request. A test can put voices
/// there, refuse a creation (<see cref="RefuseNext"/>) or hold one (<see cref="Hold"/>).
/// </summary>
internal sealed class FakeVoices
{
    private const int PageSize = 2;

    private readonly Lock _gate = new();
    private readonly List<(string Id, string Name)> _voices = [];
    private readonly List<JsonObject> _requests = [];
    private TaskCompletionSource? _held;
    private bool _refuseNext;

    /// <summary>The bodies of the creations asked for so far, in order, the refused ones among them.</summary>
    public IReadOnlyList<JsonObject> Requests
    {
        get
        {
            lock (_gate)
                return [.. _requests];
        }
    }

    /// <summary>Puts a voice in the account and returns its id.</summary>
    public string Add(string name)
    {
        lock (_gate)
        {
            var id = $"voice_{_voices.Count + 1}";
            _voices.Add((id, name));
            return id;
        }
    }

    /// <summary>Has the next creation refused, as OpenAI does for a key that may not create voices.</summary>
    public void RefuseNext()
    {
        lock (_gate)
            _refuseNext = true;
    }

    /// <summary>Has every creation wait for <see cref="Release"/>.</summary>
    public void Hold()
    {
        lock (_gate)
            _held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Release()
    {
        lock (_gate)
            _held?.TrySetResult();
    }

    internal async Task ListAsync(HttpContext context)
    {
        if (!await AuthorizedAsync(context))
            return;

        string after = context.Request.Query["after"].ToString();
        List<(string Id, string Name)> rest;
        lock (_gate)
            rest = [.. _voices.Skip(_voices.FindIndex(voice => voice.Id == after) + 1)];

        var page = rest.Take(PageSize).ToList();
        await context.Response.WriteAsJsonAsync(
            new JsonObject
            {
                ["object"] = "list",
                ["data"] = new JsonArray([.. page.Select(voice => VoiceJson(voice.Id, voice.Name))]),
                ["first_id"] = page.Count > 0 ? page[0].Id : null,
                ["last_id"] = page.Count > 0 ? page[^1].Id : null,
                ["has_more"] = rest.Count > PageSize,
            }
        );
    }

    internal async Task CreateAsync(HttpContext context)
    {
        if (!await AuthorizedAsync(context))
            return;

        var request = (await context.Request.ReadFromJsonAsync<JsonObject>())!;
        Task held;
        bool refuse;
        lock (_gate)
        {
            _requests.Add(request);
            held = _held?.Task ?? Task.CompletedTask;
            refuse = _refuseNext;
            _refuseNext = false;
        }

        if (refuse)
        {
            await AnswerErrorAsync(context, StatusCodes.Status403Forbidden, "The test refused the voice.");
            return;
        }

        await held;
        var name = request["name"]!.GetValue<string>();
        await context.Response.WriteAsJsonAsync(VoiceJson(Add(name), name));
    }

    private static JsonObject VoiceJson(string id, string name) =>
        new()
        {
            ["object"] = "audio.voice",
            ["id"] = id,
            ["name"] = name,
        };

    private static async Task<bool> AuthorizedAsync(HttpContext context)
    {
        if (context.Request.Headers.Authorization == $"Bearer {FakeLive.ApiKey}")
            return true;

        await AnswerErrorAsync(context, StatusCodes.Status401Unauthorized, "The key is not the test's.");
        return false;
    }

    private static Task AnswerErrorAsync(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new JsonObject { ["error"] = new JsonObject { ["message"] = message } });
    }
}
