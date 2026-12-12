using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The scheme API, under <c>/api/schemes</c>, as the app calls it with a token holding the client
/// role <c>user</c>: the list, a new scheme, a rename, a set active and the delete, and the track
/// routes under each scheme, each acting within the scheme its path names. A scheme is answered as
/// an object of <c>name</c> and <c>active</c>; what the store refuses answers a problem whose
/// <c>detail</c> says why: 400, 404 or 409. The routes from before schemes, under
/// <c>/api/ambient-tracks</c>, are gone.
/// </summary>
public sealed class SchemeApiTests
{
    private const string Default = TrackStore.DefaultScheme;

    private static readonly TimeSpan Length = TimeSpan.FromSeconds(1);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Every_scheme_route_answers_401_without_a_valid_token_and_403_without_the_user_role()
    {
        await using var harness = await ServerHarness.StartAsync();
        var issuer = harness.Issuer;
        await harness.MakeSchemeAsync("Christmas");
        var routes = new Dictionary<string, Func<string?, Task<HttpResponseMessage>>>
        {
            ["list"] = token => harness.ListSchemesAsync(token),
            ["new"] = token => harness.CreateSchemeAsync(token, "Easter"),
            ["change"] = token => harness.ChangeSchemeAsync(token, "Christmas", new { name = "Kerstmis", active = true }),
            ["delete"] = token => harness.DeleteSchemeAsync(token, "Christmas"),
        };
        var tokens = new Dictionary<string, (string? Token, HttpStatusCode Expected)>
        {
            ["no token"] = (null, HttpStatusCode.Unauthorized),
            ["a malformed token"] = ("not-a-token", HttpStatusCode.Unauthorized),
            ["pipeline"] = (issuer.TokenWithRoles("pipeline"), HttpStatusCode.Forbidden),
            ["user on another client"] = (
                issuer.CreateToken(clientRoles: new Dictionary<string, string[]> { ["another-client"] = ["user"] }),
                HttpStatusCode.Forbidden
            ),
            ["user as a realm role"] = (issuer.CreateToken(realmRoles: ["user"]), HttpStatusCode.Forbidden),
        };

        var answers = new Dictionary<string, (HttpStatusCode, string)>();
        foreach (var (route, call) in routes)
        foreach (var (kind, (token, _)) in tokens)
        {
            using var response = await call(token);
            answers[$"{route} with {kind}"] = (response.StatusCode, await response.Content.ReadAsStringAsync(Cancellation));
            if (response.StatusCode == HttpStatusCode.Unauthorized)
                Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        }

        Assert.Equal(
            routes.Keys.SelectMany(route => tokens.Select(token => ($"{route} with {token.Key}", (token.Value.Expected, ""))))
                .ToDictionary(),
            answers
        );
        Assert.Equal([new Scheme("Christmas", false), new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task The_list_answers_each_scheme_by_name_and_whether_it_is_active_sorted_by_name_ignoring_case()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();

        using var first = await harness.ListSchemesAsync(token);
        await harness.MakeSchemeAsync("halloween");
        await harness.MakeSchemeAsync("Christmas");
        await harness.SetActiveAsync("halloween");
        using var three = await harness.ListSchemesAsync(token);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal("application/json", first.Content.Headers.ContentType?.MediaType);
        Assert.Equal("""[{"name":"Default","active":true}]""", await first.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal(HttpStatusCode.OK, three.StatusCode);
        Assert.Equal(
            """[{"name":"Christmas","active":false},{"name":"Default","active":false},{"name":"halloween","active":true}]""",
            await three.Content.ReadAsStringAsync(Cancellation)
        );
    }

    [Fact]
    public async Task A_new_scheme_answers_201_with_the_scheme_empty_and_not_active()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();

        using var response = await harness.CreateSchemeAsync(token, "Christmas");
        using var tracks = await harness.ListTracksAsync(token, "Christmas");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("/api/schemes/Christmas", response.Headers.Location?.OriginalString);
        Assert.Equal(("Christmas", false), TrackApi.ReadScheme(await response.Content.ReadFromJsonAsync<JsonNode>(Cancellation)));
        Assert.Equal(HttpStatusCode.OK, tracks.StatusCode);
        Assert.Equal("[]", await tracks.Content.ReadAsStringAsync(Cancellation));
        Assert.Equal([new Scheme("Christmas", false), new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_new_scheme_or_a_rename_to_a_name_another_scheme_has_ignoring_case_answers_409()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        await harness.MakeSchemeAsync("Christmas");

        using var made = await harness.CreateSchemeAsync(token, "DEFAULT");
        using var renamed = await harness.ChangeSchemeAsync(token, "Christmas", new { name = "default", active = true });
        using var ownCase = await harness.ChangeSchemeAsync(token, "Christmas", new { name = "CHRISTMAS" });

        Assert.Equal(HttpStatusCode.Conflict, made.StatusCode);
        Assert.Equal("The name 'DEFAULT' is taken, by schemes/Default.", await TrackApi.ReadProblemDetailAsync(made));
        Assert.Equal(HttpStatusCode.Conflict, renamed.StatusCode);
        Assert.Equal("The name 'default' is taken, by schemes/Default.", await TrackApi.ReadProblemDetailAsync(renamed));
        Assert.Equal(("CHRISTMAS", false), await ReadSchemeAsync(ownCase));
        Assert.Equal([new Scheme("CHRISTMAS", false), new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_scheme_name_that_breaks_a_track_name_s_rules_answers_400_and_changes_nothing()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        var names = new Dictionary<string, (string Name, string Detail)>
        {
            ["an empty name"] = ("", "A scheme's name cannot be empty."),
            ["a slash"] = ("Kerst/mis", "A scheme's name cannot hold '/'."),
            ["a trailing dot"] = ("Christmas.", "A scheme's name cannot start or end with a space or a dot."),
            ["81 characters"] = (
                new string('a', TrackStore.MaxNameLength + 1),
                "A scheme's name is at most 80 characters, and this one has 81."
            ),
        };

        var answers = new Dictionary<string, (HttpStatusCode, string?)>();
        foreach (var (kind, (name, _)) in names)
        {
            using var made = await harness.CreateSchemeAsync(token, name);
            answers[$"a new scheme of {kind}"] = (made.StatusCode, await TrackApi.ReadProblemDetailAsync(made));
            using var renamed = await harness.ChangeSchemeAsync(token, Default, new { name });
            answers[$"a rename to {kind}"] = (renamed.StatusCode, await TrackApi.ReadProblemDetailAsync(renamed));
        }

        Assert.Equal(
            names
                .SelectMany(name =>
                    new[] { $"a new scheme of {name.Key}", $"a rename to {name.Key}" }.Select(call =>
                        (call, (HttpStatusCode.BadRequest, (string?)name.Value.Detail))
                    )
                )
                .ToDictionary(),
            answers
        );
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_new_scheme_that_is_not_a_JSON_object_of_a_name_answers_400()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        var bodies = new Dictionary<string, HttpContent?>
        {
            ["no body"] = null,
            ["plain text"] = new StringContent("""{"name":"Christmas"}""", Encoding.UTF8, "text/plain"),
            ["no JSON"] = new StringContent("", Encoding.UTF8, "application/json"),
            ["broken JSON"] = new StringContent("""{"name":""", Encoding.UTF8, "application/json"),
            ["null"] = new StringContent("null", Encoding.UTF8, "application/json"),
            ["an array"] = new StringContent("""["Christmas"]""", Encoding.UTF8, "application/json"),
            ["name as a number"] = new StringContent("""{"name":5}""", Encoding.UTF8, "application/json"),
            ["no name"] = new StringContent("{}", Encoding.UTF8, "application/json"),
            ["name as null"] = new StringContent("""{"name":null}""", Encoding.UTF8, "application/json"),
            ["active alone"] = new StringContent("""{"active":true}""", Encoding.UTF8, "application/json"),
        };

        var answers = new Dictionary<string, (HttpStatusCode, string?)>();
        foreach (var (kind, body) in bodies)
        {
            using var response = await harness.SendAsync(HttpMethod.Post, "/api/schemes", token, body);
            answers[kind] = (response.StatusCode, await TrackApi.ReadProblemDetailAsync(response));
        }

        Assert.Equal(
            bodies.Keys.ToDictionary(
                kind => kind,
                _ => (HttpStatusCode.BadRequest, (string?)"A new scheme is a JSON object of a name.")
            ),
            answers
        );
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_change_of_a_scheme_that_is_not_a_JSON_object_of_name_active_or_both_answers_400()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        await harness.MakeSchemeAsync("Christmas");
        var changes = new Dictionary<string, HttpContent>
        {
            ["plain text"] = new StringContent("""{"active":true}""", Encoding.UTF8, "text/plain"),
            ["no JSON"] = new StringContent("", Encoding.UTF8, "application/json"),
            ["broken JSON"] = new StringContent("""{"active":""", Encoding.UTF8, "application/json"),
            ["null"] = new StringContent("null", Encoding.UTF8, "application/json"),
            ["an array"] = new StringContent("[true]", Encoding.UTF8, "application/json"),
            ["name as a number"] = new StringContent("""{"name":5}""", Encoding.UTF8, "application/json"),
            ["active as a string"] = new StringContent("""{"active":"true"}""", Encoding.UTF8, "application/json"),
            ["active as a number"] = new StringContent("""{"active":1}""", Encoding.UTF8, "application/json"),
        };

        var answers = new Dictionary<string, (HttpStatusCode, string?)>();
        foreach (var (kind, change) in changes)
        {
            using var response = await harness.ChangeSchemeAsync(token, "Christmas", change);
            answers[kind] = (response.StatusCode, await TrackApi.ReadProblemDetailAsync(response));
        }

        Assert.Equal(
            changes.Keys.ToDictionary(
                kind => kind,
                _ => (HttpStatusCode.BadRequest, (string?)"A change of a scheme is a JSON object of name, active or both.")
            ),
            answers
        );
        Assert.Equal([new Scheme("Christmas", false), new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_change_that_sets_a_scheme_not_active_answers_400_and_changes_nothing()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        await harness.MakeSchemeAsync("Christmas");

        using var active = await harness.ChangeSchemeAsync(token, Default, new { active = false });
        using var renamed = await harness.ChangeSchemeAsync(token, "Christmas", new { name = "Kerstmis", active = false });

        foreach (var response in new[] { active, renamed })
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "A scheme stops being active only when another scheme is set active.",
                await TrackApi.ReadProblemDetailAsync(response)
            );
        }
        Assert.Equal([new Scheme("Christmas", false), new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_rename_answers_200_with_the_scheme_as_it_now_is_and_its_tracks_go_along()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", await Tracks.RecordingAsync("wav", Length), "Christmas");
        await harness.UploadAsync("Sleigh", await Tracks.RecordingAsync("wav", Length), "Christmas");
        await harness.SetStateAsync("Sleigh", TrackState.Occasional, "Christmas");

        using var renamed = await harness.ChangeSchemeAsync(token, "christmas", new { name = "Kerstmis" });
        using var tracks = await harness.ListTracksAsync(token, "Kerstmis");
        using var gone = await harness.ListTracksAsync(token, "Christmas");
        using var renamedActive = await harness.ChangeSchemeAsync(token, Default, new { name = "Thuis" });
        using var nothing = await harness.ChangeSchemeAsync(token, "Kerstmis", new { });
        using var nulls = await harness.ChangeSchemeAsync(
            token,
            "Kerstmis",
            new StringContent("""{"name":null,"active":null}""", Encoding.UTF8, "application/json")
        );

        Assert.Equal(("Kerstmis", false), await ReadSchemeAsync(renamed));
        Assert.Equal(HttpStatusCode.OK, tracks.StatusCode);
        Assert.Equal(
            """[{"name":"Bells","state":"ambient","duration":1},{"name":"Sleigh","state":"occasional","duration":1}]""",
            await tracks.Content.ReadAsStringAsync(Cancellation)
        );
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        Assert.Equal("There is no scheme named 'Christmas'.", await TrackApi.ReadProblemDetailAsync(gone));
        Assert.Equal(("Thuis", true), await ReadSchemeAsync(renamedActive));
        Assert.Equal(("Kerstmis", false), await ReadSchemeAsync(nothing));
        Assert.Equal(("Kerstmis", false), await ReadSchemeAsync(nulls));
        Assert.Equal([new Scheme("Kerstmis", false), new Scheme("Thuis", true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_scheme_set_active_answers_200_takes_over_from_the_one_before_and_set_again_changes_nothing()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        await harness.MakeSchemeAsync("Christmas");
        await harness.MakeSchemeAsync("Easter");

        using var set = await harness.ChangeSchemeAsync(token, "CHRISTMAS", new { active = true });
        var afterSet = await harness.SchemesAsync();
        using var again = await harness.ChangeSchemeAsync(token, "Christmas", new { active = true });
        var afterAgain = await harness.SchemesAsync();
        using var both = await harness.ChangeSchemeAsync(token, "Easter", new { name = "Pasen", active = true });

        Assert.Equal(("Christmas", true), await ReadSchemeAsync(set));
        Assert.Equal([new Scheme("Christmas", true), new Scheme(Default, false), new Scheme("Easter", false)], afterSet);
        Assert.Equal(("Christmas", true), await ReadSchemeAsync(again));
        Assert.Equal(afterSet, afterAgain);
        Assert.Equal(("Pasen", true), await ReadSchemeAsync(both));
        Assert.Equal(
            [new Scheme("Christmas", false), new Scheme(Default, false), new Scheme("Pasen", true)],
            await harness.SchemesAsync()
        );
    }

    [Fact]
    public async Task A_scheme_set_active_is_the_one_the_next_ambient_start_picks_from()
    {
        await using var harness = await ServerHarness.StartAsync();
        var toilet = await harness.AddToiletAsync("0x0b0001");
        await harness.UploadAsync("Rain", await Tracks.WhiteNoiseAsync("wav", Length, seed: 1));
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", await Tracks.WhiteNoiseAsync("wav", Length, seed: 2), "Christmas");

        var before = await harness.PlayAmbientAsync(toilet);
        await harness.EndAmbientAsync(toilet);
        using var set = await harness.ChangeSchemeAsync(harness.UserToken(), "Christmas", new { active = true });
        var after = await harness.PlayAmbientAsync(toilet);
        await harness.EndAmbientAsync(toilet);

        Assert.Equal("Rain", before);
        Assert.Equal(("Christmas", true), await ReadSchemeAsync(set));
        Assert.Equal("Bells", after);
    }

    [Fact]
    public async Task A_delete_answers_204_and_removes_the_scheme_and_every_track_in_it()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        var recording = await Tracks.RecordingAsync("wav", Length);
        await harness.UploadAsync("Rain", recording);
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", recording, "Christmas");
        await harness.UploadAsync("Sleigh", recording, "Christmas");
        await harness.SetStateAsync("Sleigh", TrackState.Occasional, "Christmas");

        using var deleted = await harness.DeleteSchemeAsync(token, "CHRISTMAS");
        using var tracks = await harness.ListTracksAsync(token, "Christmas");

        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal("", await deleted.Content.ReadAsStringAsync(Cancellation));
        Assert.False(Directory.Exists(harness.SchemeDirectory("Christmas")));
        Assert.Equal(HttpStatusCode.NotFound, tracks.StatusCode);
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("enabled"));
    }

    [Fact]
    public async Task A_delete_of_the_active_scheme_answers_409_saying_to_set_another_scheme_active_first()
    {
        await using var harness = await ServerHarness.StartAsync();
        await harness.UploadAsync("Rain", await Tracks.RecordingAsync("wav", Length));
        await harness.MakeSchemeAsync("Christmas");

        using var response = await harness.DeleteSchemeAsync(harness.UserToken(), "default");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(
            "The scheme 'Default' is the active one. Set another scheme active first.",
            await TrackApi.ReadProblemDetailAsync(response)
        );
        Assert.Equal([new Scheme("Christmas", false), new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("enabled"));
    }

    [Fact]
    public async Task A_change_or_delete_of_a_name_no_scheme_has_answers_404()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();

        using var renamed = await harness.ChangeSchemeAsync(token, "Easter", new { name = "Pasen" });
        using var set = await harness.ChangeSchemeAsync(token, "Easter", new { active = true });
        using var deleted = await harness.DeleteSchemeAsync(token, "Easter");

        foreach (var response in new[] { renamed, set, deleted })
        {
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
            Assert.Equal("There is no scheme named 'Easter'.", await TrackApi.ReadProblemDetailAsync(response));
        }
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task Every_track_route_naming_a_scheme_no_scheme_has_answers_404_naming_the_scheme()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        var recording = await Tracks.RecordingAsync("wav", Length);
        await harness.UploadAsync("Rain", recording);
        var routes = new Dictionary<string, Func<Task<HttpResponseMessage>>>
        {
            ["list"] = () => harness.ListTracksAsync(token, "Easter"),
            ["upload"] = () => harness.UploadTrackAsync(token, "Rain", recording, "Easter"),
            ["change"] = () => harness.ChangeTrackAsync(token, "Rain", new { state = "disabled" }, "Easter"),
            ["delete"] = () => harness.DeleteTrackAsync(token, "Rain", "Easter"),
            ["audio"] = () => harness.GetTrackAudioAsync(token, "Rain", scheme: "Easter"),
        };

        var answers = new Dictionary<string, (HttpStatusCode, string?)>();
        foreach (var (route, call) in routes)
        {
            using var response = await call();
            answers[route] = (response.StatusCode, await TrackApi.ReadProblemDetailAsync(response));
        }

        Assert.Equal(
            routes.Keys.ToDictionary(
                route => route,
                _ => (HttpStatusCode.NotFound, (string?)"There is no scheme named 'Easter'.")
            ),
            answers
        );
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("enabled"));
        Assert.Empty(harness.IncomingFiles());
    }

    [Fact]
    public async Task A_track_name_two_schemes_each_hold_is_a_track_of_each_and_no_call_through_one_reaches_the_other()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        await harness.MakeSchemeAsync("Christmas");
        var rain = await Tracks.WhiteNoiseAsync("wav", Length, seed: 1);
        var christmasRain = await Tracks.WhiteNoiseAsync("wav", Length, seed: 2);

        using var uploaded = await harness.UploadTrackAsync(token, "Rain", rain);
        using var uploadedChristmas = await harness.UploadTrackAsync(token, "Rain", christmasRain, "Christmas");
        using var taken = await harness.UploadTrackAsync(token, "RAIN", rain, "Christmas");
        using var disabled = await harness.ChangeTrackAsync(token, "Rain", new { state = "disabled" }, "Christmas");
        using var list = await harness.ListTracksAsync(token);
        using var christmasList = await harness.ListTracksAsync(token, "Christmas");
        using var audio = await harness.GetTrackAudioAsync(token, "Rain");
        using var christmasAudio = await harness.GetTrackAudioAsync(token, "Rain", scheme: "Christmas");
        using var deleted = await harness.DeleteTrackAsync(token, "Rain", "Christmas");

        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        Assert.Equal("/api/schemes/Default/tracks/Rain", uploaded.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Created, uploadedChristmas.StatusCode);
        Assert.Equal("/api/schemes/Christmas/tracks/Rain", uploadedChristmas.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.Equal("The name 'RAIN' is taken, by enabled/Rain.wav.", await TrackApi.ReadProblemDetailAsync(taken));
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        Assert.Equal(
            """[{"name":"Rain","state":"ambient","duration":1}]""",
            await list.Content.ReadAsStringAsync(Cancellation)
        );
        Assert.Equal(
            """[{"name":"Rain","state":"disabled","duration":1}]""",
            await christmasList.Content.ReadAsStringAsync(Cancellation)
        );
        Assert.Equal(rain, await audio.Content.ReadAsByteArrayAsync(Cancellation));
        Assert.Equal(christmasRain, await christmasAudio.Content.ReadAsByteArrayAsync(Cancellation));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("enabled"));
        Assert.All(
            new[] { "enabled", "occasional", "disabled" },
            folder => Assert.Empty(harness.AmbientFiles(folder, "Christmas"))
        );
    }

    [Fact]
    public async Task A_scheme_is_named_in_the_path_by_its_name_URL_encoded_in_any_case()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        const string name = "Kerst #2 + 50% — één";
        const string encoded = "/api/schemes/Kerst%20%232%20%2B%2050%25%20%E2%80%94%20%C3%A9%C3%A9n";

        using var made = await harness.CreateSchemeAsync(token, name);
        using var uploaded = await harness.UploadTrackAsync(
            token,
            "Bells",
            await Tracks.RecordingAsync("wav", Length),
            name.ToUpperInvariant()
        );
        using var tracks = await harness.ListTracksAsync(token, name.ToLowerInvariant());
        using var set = await harness.ChangeSchemeAsync(token, name.ToUpperInvariant(), new { active = true });
        await harness.SetActiveAsync(Default);
        using var deleted = await harness.DeleteSchemeAsync(token, name.ToLowerInvariant());

        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        Assert.Equal(encoded, made.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Created, uploaded.StatusCode);
        Assert.Equal($"{encoded}/tracks/Bells", uploaded.Headers.Location?.OriginalString);
        Assert.Equal(
            """[{"name":"Bells","state":"ambient","duration":1}]""",
            await tracks.Content.ReadAsStringAsync(Cancellation)
        );
        Assert.Equal((name, true), await ReadSchemeAsync(set));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task Today_s_track_routes_under_api_ambient_tracks_answer_404()
    {
        await using var harness = await ServerHarness.StartAsync();
        var token = harness.UserToken();
        var recording = await Tracks.RecordingAsync("wav", Length);
        await harness.UploadAsync("Rain", recording);
        var calls = new Dictionary<string, (HttpMethod Method, string Path, HttpContent? Body)>
        {
            ["list"] = (HttpMethod.Get, "/api/ambient-tracks", null),
            ["upload"] = (HttpMethod.Post, "/api/ambient-tracks", TrackApi.UploadForm("Snow", new ByteArrayContent(recording))),
            ["change"] = (HttpMethod.Patch, "/api/ambient-tracks/Rain", JsonContent.Create(new { state = "disabled" })),
            ["delete"] = (HttpMethod.Delete, "/api/ambient-tracks/Rain", null),
            ["audio"] = (HttpMethod.Get, "/api/ambient-tracks/Rain/audio", null),
        };

        var answers = new Dictionary<string, HttpStatusCode>();
        foreach (var (call, (method, path, body)) in calls)
        {
            using var response = await harness.SendAsync(method, path, token, body);
            answers[call] = response.StatusCode;
        }

        Assert.Equal(calls.Keys.ToDictionary(call => call, _ => HttpStatusCode.NotFound), answers);
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("enabled"));
    }

    private static async Task<(string Name, bool Active)> ReadSchemeAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return TrackApi.ReadScheme(await response.Content.ReadFromJsonAsync<JsonNode>(Cancellation));
    }
}
