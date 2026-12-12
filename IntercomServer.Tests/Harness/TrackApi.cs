using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace IntercomServer.Tests.Harness;

/// <summary>
/// The schemes and their tracks under <c>/api/schemes</c>, driven as the app calls them. Where a
/// test names no scheme, a track call is one of <see cref="TrackStore.DefaultScheme"/>, the active
/// scheme of a server started on an empty data volume.
/// </summary>
internal static class TrackApi
{
    private const string Default = TrackStore.DefaultScheme;

    /// <summary>The path of the scheme named <paramref name="scheme"/>, its name URL-encoded.</summary>
    public static string SchemePath(string scheme) => $"/api/schemes/{Uri.EscapeDataString(scheme)}";

    /// <summary>The path of the tracks of <paramref name="scheme"/>.</summary>
    public static string TracksPath(string scheme = Default) => $"{SchemePath(scheme)}/tracks";

    /// <summary>The path of the track named <paramref name="name"/> of <paramref name="scheme"/>, each name URL-encoded.</summary>
    public static string TrackPath(string name, string scheme = Default) =>
        $"{TracksPath(scheme)}/{Uri.EscapeDataString(name)}";

    /// <summary>A token holding the client role the track API asks for.</summary>
    public static string UserToken(this ServerHarness harness) => harness.Issuer.TokenWithRoles("user");

    public static Task<HttpResponseMessage> ListSchemesAsync(this ServerHarness harness, string? token) =>
        harness.SendAsync(HttpMethod.Get, "/api/schemes", token);

    /// <summary>Makes the scheme <paramref name="name"/>, sent as a JSON object of its name.</summary>
    public static Task<HttpResponseMessage> CreateSchemeAsync(this ServerHarness harness, string? token, string name) =>
        harness.CreateSchemeAsync(token, JsonContent.Create(new { name }));

    public static Task<HttpResponseMessage> CreateSchemeAsync(this ServerHarness harness, string? token, HttpContent scheme) =>
        harness.SendAsync(HttpMethod.Post, "/api/schemes", token, scheme);

    /// <summary>Changes the scheme named <paramref name="scheme"/> by <paramref name="change"/>, sent as JSON.</summary>
    public static Task<HttpResponseMessage> ChangeSchemeAsync(
        this ServerHarness harness,
        string? token,
        string scheme,
        object change
    ) => harness.ChangeSchemeAsync(token, scheme, JsonContent.Create(change));

    public static Task<HttpResponseMessage> ChangeSchemeAsync(
        this ServerHarness harness,
        string? token,
        string scheme,
        HttpContent change
    ) => harness.SendAsync(HttpMethod.Patch, SchemePath(scheme), token, change);

    public static Task<HttpResponseMessage> DeleteSchemeAsync(this ServerHarness harness, string? token, string scheme) =>
        harness.SendAsync(HttpMethod.Delete, SchemePath(scheme), token);

    /// <summary>Sets the scheme <paramref name="name"/> active through the API, asserting it was set.</summary>
    public static async Task SetActiveAsync(this ServerHarness harness, string name)
    {
        using var response = await harness.ChangeSchemeAsync(harness.UserToken(), name, new { active = true });
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Setting '{name}' active answered {(int)response.StatusCode}: {body}");
        Assert.Equal((name, true), ReadScheme(JsonNode.Parse(body)));
    }

    public static Task<HttpResponseMessage> ListTracksAsync(this ServerHarness harness, string? token, string scheme = Default) =>
        harness.SendAsync(HttpMethod.Get, TracksPath(scheme), token);

    /// <summary>Uploads <paramref name="file"/> as the track <paramref name="name"/>, with <see cref="UploadForm"/>.</summary>
    public static Task<HttpResponseMessage> UploadTrackAsync(
        this ServerHarness harness,
        string? token,
        string name,
        byte[] file,
        string scheme = Default
    ) => harness.UploadTrackAsync(token, UploadForm(name, new ByteArrayContent(file)), scheme);

    public static Task<HttpResponseMessage> UploadTrackAsync(
        this ServerHarness harness,
        string? token,
        HttpContent form,
        string scheme = Default
    ) => harness.SendAsync(HttpMethod.Post, TracksPath(scheme), token, form);

    /// <summary>An upload as the app sends it: a multipart form of <c>name</c>, then <c>file</c>.</summary>
    public static MultipartFormDataContent UploadForm(string name, HttpContent file) =>
        new() { { new StringContent(name), "name" }, { file, "file", "recording.m4a" } };

    /// <summary>Changes the track named <paramref name="name"/> by <paramref name="change"/>, sent as JSON.</summary>
    public static Task<HttpResponseMessage> ChangeTrackAsync(
        this ServerHarness harness,
        string? token,
        string name,
        object change,
        string scheme = Default
    ) => harness.ChangeTrackAsync(token, name, JsonContent.Create(change), scheme);

    public static Task<HttpResponseMessage> ChangeTrackAsync(
        this ServerHarness harness,
        string? token,
        string name,
        HttpContent change,
        string scheme = Default
    ) => harness.SendAsync(HttpMethod.Patch, TrackPath(name, scheme), token, change);

    public static Task<HttpResponseMessage> DeleteTrackAsync(
        this ServerHarness harness,
        string? token,
        string name,
        string scheme = Default
    ) => harness.SendAsync(HttpMethod.Delete, TrackPath(name, scheme), token);

    public static Task<HttpResponseMessage> GetTrackAudioAsync(
        this ServerHarness harness,
        string? token,
        string name,
        RangeHeaderValue? range = null,
        string scheme = Default
    ) => harness.SendAsync(HttpMethod.Get, $"{TrackPath(name, scheme)}/audio", token, range: range);

    /// <summary>
    /// The track an answer holds, an object of exactly <c>name</c>, <c>state</c> and
    /// <c>duration</c>.
    /// </summary>
    public static (string Name, string State, double Duration) ReadTrack(JsonNode? answer)
    {
        var track = Assert.IsType<JsonObject>(answer);
        Assert.Equal(["duration", "name", "state"], track.Select(property => property.Key).Order(StringComparer.Ordinal));
        return ((string)track["name"]!, (string)track["state"]!, (double)track["duration"]!);
    }

    /// <summary>The scheme an answer holds, an object of exactly <c>name</c> and <c>active</c>.</summary>
    public static (string Name, bool Active) ReadScheme(JsonNode? answer)
    {
        var scheme = Assert.IsType<JsonObject>(answer);
        Assert.Equal(["active", "name"], scheme.Select(property => property.Key).Order(StringComparer.Ordinal));
        return ((string)scheme["name"]!, (bool)scheme["active"]!);
    }

    /// <summary>The <c>detail</c> of a problem the server answered, asserting the answer is one.</summary>
    public static async Task<string?> ReadProblemDetailAsync(HttpResponseMessage response)
    {
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = JsonNode.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return (string?)problem?["detail"];
    }

    /// <summary>Sends a request to <paramref name="path"/>, with <paramref name="token"/> as its bearer token when there is one.</summary>
    internal static async Task<HttpResponseMessage> SendAsync(
        this ServerHarness harness,
        HttpMethod method,
        string path,
        string? token,
        HttpContent? content = null,
        RangeHeaderValue? range = null
    )
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (token != null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Range = range;

        return await harness.SendAsync(request);
    }
}
