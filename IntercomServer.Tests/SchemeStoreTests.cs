using System.Text.Json.Nodes;
using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The schemes of the track store: named sets of tracks, each a folder of
/// <c>&lt;DATA_DIR&gt;/ambient/schemes</c> named by its name, holding its tracks in the three state
/// folders. A scheme's name keeps a track name's rules and is unique among the schemes, ignoring
/// case; a track's name is unique within its scheme alone. One scheme is active, the one
/// <c>active.json</c> names: a new scheme is not, one set active takes over from the one before,
/// and the active scheme is never deleted. A deleted scheme takes every track in it along. A
/// folder of the schemes that breaks the rules is no scheme, and a record that names no scheme
/// leaves none active, each logged. The volume keeps the schemes, their tracks and the active one
/// across a restart.
/// </summary>
public sealed class SchemeStoreTests
{
    private const string Default = TrackStore.DefaultScheme;

    private static readonly TimeSpan Length = TimeSpan.FromSeconds(1);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_server_on_an_empty_volume_has_the_scheme_Default_empty_and_active()
    {
        await using var harness = await ServerHarness.StartAsync();

        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.Empty(await harness.TracksAsync());
        Assert.Equal(
            ["disabled", "enabled", "occasional"],
            Directory.GetDirectories(harness.SchemeDirectory()).Select(Path.GetFileName).Order(StringComparer.Ordinal)
        );
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["scheme"] = Default }, await ActiveRecordAsync(harness.DataDirectory)));
    }

    [Fact]
    public async Task A_scheme_is_made_empty_and_not_active_renamed_with_its_tracks_and_deleted_with_every_track_in_it()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();
        var bells = await Tracks.RecordingAsync("wav", Length);

        var made = await store.MakeSchemeAsync("Christmas", Cancellation);
        var madeEmpty = await harness.TracksAsync("Christmas");
        await harness.UploadAsync("Bells", bells, "Christmas");
        await harness.UploadAsync("Sleigh", bells, "Christmas");
        await harness.SetStateAsync("Sleigh", TrackState.Occasional, "Christmas");
        var renamed = await store.UpdateSchemeAsync("christmas", "Kerstmis", false, Cancellation);
        var afterRename = await harness.SchemesAsync();
        var renamedTracks = await harness.TracksAsync("Kerstmis");
        var gone = await store.ListAsync("Christmas", Cancellation);
        var deleted = await store.DeleteSchemeAsync("KERSTMIS", Cancellation);

        Assert.Equal(new Scheme("Christmas", false), made.Scheme);
        Assert.Empty(madeEmpty);
        Assert.Equal(new Scheme("Kerstmis", false), renamed.Scheme);
        Assert.Equal([new Scheme(Default, true), new Scheme("Kerstmis", false)], afterRename);
        Assert.Equal(
            [("Bells", TrackState.Ambient), ("Sleigh", TrackState.Occasional)],
            renamedTracks.Select(track => (track.Name, track.State))
        );
        Assert.Equal(Path.Combine(harness.SchemeDirectory("Kerstmis"), "enabled", "Bells.wav"), renamedTracks[0].Path);
        Assert.Null(gone);
        Assert.Equal(new Scheme("Kerstmis", false), deleted.Scheme);
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.Equal([harness.SchemeDirectory()], Directory.GetDirectories(Path.Combine(harness.AmbientDirectory(), "schemes")));
        Assert.Null(await store.ListAsync("Kerstmis", Cancellation));
    }

    [Fact]
    public async Task A_scheme_name_that_breaks_a_track_name_s_rules_is_refused_and_changes_nothing()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();

        foreach (var name in TrackStoreTests.BrokenNames)
        {
            var made = await store.MakeSchemeAsync(name, Cancellation);
            var renamed = await store.UpdateSchemeAsync(Default, name, true, Cancellation);

            Assert.True(made.Refusal == SchemeRefusal.InvalidName, $"Making '{name}' was {made.Refusal?.ToString() ?? "taken"}.");
            Assert.True(renamed.Refusal == SchemeRefusal.InvalidName, $"Renaming to '{name}' was {renamed.Refusal?.ToString() ?? "taken"}.");
        }

        Assert.Equal("A scheme's name cannot hold '/'.", (await store.MakeSchemeAsync("Rain/Snow", Cancellation)).Detail);
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.Equal([harness.SchemeDirectory()], Directory.GetDirectories(Path.Combine(harness.AmbientDirectory(), "schemes")));
    }

    [Fact]
    public async Task A_name_another_scheme_has_ignoring_case_is_refused_and_a_rename_to_another_case_of_its_own_is_taken()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();
        await harness.MakeSchemeAsync("Christmas");

        var made = await store.MakeSchemeAsync("CHRISTMAS", Cancellation);
        var renamed = await store.UpdateSchemeAsync(Default, "christmas", false, Cancellation);
        var ownCase = await store.UpdateSchemeAsync("Christmas", "CHRISTMAS", false, Cancellation);

        Assert.Equal(SchemeRefusal.NameTaken, made.Refusal);
        Assert.Equal("The name 'CHRISTMAS' is taken, by schemes/Christmas.", made.Detail);
        Assert.Equal(SchemeRefusal.NameTaken, renamed.Refusal);
        Assert.Equal(new Scheme("CHRISTMAS", false), ownCase.Scheme);
        Assert.Equal([new Scheme("CHRISTMAS", false), new Scheme(Default, true)], await harness.SchemesAsync());
        Assert.True(Directory.Exists(harness.SchemeDirectory("CHRISTMAS")));
        Assert.False(Directory.Exists(harness.SchemeDirectory("Christmas")));
    }

    [Fact]
    public async Task A_call_naming_a_scheme_no_folder_has_is_refused_saying_so()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();
        var recording = await Tracks.RecordingAsync("wav", Length);

        var changed = await store.UpdateSchemeAsync("Easter", "Pasen", true, Cancellation);
        var deleted = await store.DeleteSchemeAsync("Easter", Cancellation);
        var uploaded = await harness.UploadAsync("Rain", recording, "Easter");
        var trackChanged = await store.UpdateAsync("Easter", "Rain", null, TrackState.Disabled, Cancellation);
        var trackDeleted = await store.DeleteAsync("Easter", "Rain", Cancellation);

        Assert.Equal((SchemeRefusal.NotFound, "There is no scheme named 'Easter'."), (changed.Refusal, changed.Detail));
        Assert.Equal((SchemeRefusal.NotFound, "There is no scheme named 'Easter'."), (deleted.Refusal, deleted.Detail));
        Assert.All(
            new[] { uploaded, trackChanged, trackDeleted },
            result => Assert.Equal((TrackRefusal.NotFound, "There is no scheme named 'Easter'."), (result.Refusal, result.Detail))
        );
        Assert.Null(await store.ListAsync("Easter", Cancellation));
        Assert.Null(await store.OpenAsync("Easter", "Rain", Cancellation));
        Assert.Empty(harness.IncomingFiles());
        Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task A_scheme_set_active_takes_over_from_the_one_before_and_the_active_scheme_is_not_deleted()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", await Tracks.RecordingAsync("wav", Length), "Christmas");

        var set = await store.UpdateSchemeAsync("CHRISTMAS", null, true, Cancellation);
        var afterSet = await harness.SchemesAsync();
        var record = await ActiveRecordAsync(harness.DataDirectory);
        var again = await store.UpdateSchemeAsync("Christmas", null, true, Cancellation);
        var deleteActive = await store.DeleteSchemeAsync("Christmas", Cancellation);
        var deleteDefault = await store.DeleteSchemeAsync(Default, Cancellation);

        Assert.Equal(new Scheme("Christmas", true), set.Scheme);
        Assert.Equal([new Scheme("Christmas", true), new Scheme(Default, false)], afterSet);
        Assert.True(JsonNode.DeepEquals(new JsonObject { ["scheme"] = "Christmas" }, record));
        Assert.Equal(new Scheme("Christmas", true), again.Scheme);
        Assert.Equal(SchemeRefusal.Active, deleteActive.Refusal);
        Assert.Equal("The scheme 'Christmas' is the active one. Set another scheme active first.", deleteActive.Detail);
        Assert.Equal(["Bells.wav"], harness.AmbientFiles("enabled", "Christmas"));
        Assert.Equal(new Scheme(Default, false), deleteDefault.Scheme);
        Assert.Equal([new Scheme("Christmas", true)], await harness.SchemesAsync());
    }

    [Fact]
    public async Task The_schemes_their_tracks_in_their_states_and_the_active_one_hold_across_a_restart_a_renamed_active_one_too()
    {
        await using var first = await ServerHarness.StartAsync();
        var recording = await Tracks.RecordingAsync("wav", Length);
        await first.UploadAsync("Rain", recording);
        await first.UploadAsync("Owl", recording);
        await first.SetStateAsync("Owl", TrackState.Occasional);
        await first.MakeSchemeAsync("Christmas");
        await first.UploadAsync("Bells", recording, "Christmas");
        await first.UploadAsync("Rain", recording, "Christmas");
        await first.SetStateAsync("Rain", TrackState.Disabled, "Christmas");
        await first.MakeSchemeAsync("Halloween");
        await first.SetActiveAsync("Christmas");
        await first.StopServerAsync();

        await using (var second = await RestartAsync(first))
        {
            Assert.Equal(
                [new Scheme("Christmas", true), new Scheme(Default, false), new Scheme("Halloween", false)],
                await second.SchemesAsync()
            );
            Assert.Equal(
                [("Owl", TrackState.Occasional), ("Rain", TrackState.Ambient)],
                (await second.TracksAsync()).Select(track => (track.Name, track.State))
            );
            Assert.Equal(
                [("Bells", TrackState.Ambient), ("Rain", TrackState.Disabled)],
                (await second.TracksAsync("Christmas")).Select(track => (track.Name, track.State))
            );
            Assert.Empty(await second.TracksAsync("Halloween"));

            var renamed = await second.TrackStore().UpdateSchemeAsync("Christmas", "Kerstmis", false, Cancellation);
            Assert.Equal(new Scheme("Kerstmis", true), renamed.Scheme);
            await second.StopServerAsync();
        }

        await using var third = await RestartAsync(first);
        Assert.Equal(
            [new Scheme(Default, false), new Scheme("Halloween", false), new Scheme("Kerstmis", true)],
            await third.SchemesAsync()
        );
        Assert.Equal(
            [("Bells", TrackState.Ambient), ("Rain", TrackState.Disabled)],
            (await third.TracksAsync("Kerstmis")).Select(track => (track.Name, track.State))
        );
    }

    [Fact]
    public async Task A_track_name_is_unique_within_its_scheme_and_two_schemes_each_hold_a_track_of_one_name()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();
        var rain = await Tracks.RecordingAsync("wav", Length);
        var otherRain = await Tracks.RecordingAsync("m4a", TimeSpan.FromSeconds(2));
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Rain", rain);

        var second = await harness.UploadAsync("Rain", otherRain, "Christmas");
        var taken = await harness.UploadAsync("RAIN", otherRain, "Christmas");
        var disabled = await store.UpdateAsync(Default, "Rain", null, TrackState.Disabled, Cancellation);

        Assert.Equal(Path.Combine(harness.SchemeDirectory("Christmas"), "enabled", "Rain.m4a"), second.Track?.Path);
        Assert.Equal(TrackRefusal.NameTaken, taken.Refusal);
        Assert.Equal("The name 'RAIN' is taken, by enabled/Rain.m4a.", taken.Detail);
        Assert.Equal(TrackState.Disabled, disabled.Track?.State);
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("disabled"));
        Assert.Equal(["Rain.m4a"], harness.AmbientFiles("enabled", "Christmas"));

        var opened = Assert.NotNull(await store.OpenAsync("Christmas", "rain", Cancellation));
        await using (opened.Audio)
        {
            using var read = new MemoryStream();
            await opened.Audio.CopyToAsync(read, Cancellation);
            Assert.Equal(otherRain, read.ToArray());
        }

        var deleted = await store.DeleteAsync("Christmas", "Rain", Cancellation);
        Assert.Equal(TrackState.Ambient, deleted.Track?.State);
        Assert.Empty(await harness.TracksAsync("Christmas"));
        Assert.Equal(["Rain.wav"], harness.AmbientFiles("disabled"));
        Assert.Equal(rain, await File.ReadAllBytesAsync(Path.Combine(harness.SchemeDirectory(), "disabled", "Rain.wav"), Cancellation));
    }

    [Fact]
    public async Task A_track_of_one_scheme_is_never_listed_changed_opened_or_deleted_through_another()
    {
        await using var harness = await ServerHarness.StartAsync();
        var store = harness.TrackStore();
        await harness.MakeSchemeAsync("Christmas");
        await harness.UploadAsync("Bells", await Tracks.RecordingAsync("wav", Length), "Christmas");

        var listed = await harness.TracksAsync();
        var changed = await store.UpdateAsync(Default, "Bells", null, TrackState.Disabled, Cancellation);
        var opened = await store.OpenAsync(Default, "Bells", Cancellation);
        var deleted = await store.DeleteAsync(Default, "Bells", Cancellation);

        Assert.Empty(listed);
        Assert.Equal((TrackRefusal.NotFound, "There is no track named 'Bells'."), (changed.Refusal, changed.Detail));
        Assert.Null(opened);
        Assert.Equal(TrackRefusal.NotFound, deleted.Refusal);
        Assert.Equal(["Bells.wav"], harness.AmbientFiles("enabled", "Christmas"));
        Assert.Equal(["Bells"], (await harness.TracksAsync("Christmas")).Select(track => track.Name));
    }

    [Fact]
    public async Task A_folder_that_breaks_a_scheme_s_rules_or_shares_its_name_ignoring_case_is_no_scheme_and_is_logged_once()
    {
        using var log = ServerLog.Capture();
        await using var harness = await ServerHarness.StartAsync();
        var schemes = Path.Combine(harness.AmbientDirectory(), "schemes");
        foreach (var folder in new[] { ".Hidden", "Twin", "twin", "Christmas" })
            Directory.CreateDirectory(Path.Combine(schemes, folder));

        var listed = await harness.SchemesAsync();
        var listedAgain = await harness.SchemesAsync();
        var taken = await harness.TrackStore().MakeSchemeAsync("TWIN", Cancellation);

        Assert.Equal([new Scheme("Christmas", false), new Scheme(Default, true)], listed);
        Assert.Equal(listed, listedAgain);
        Assert.Empty(await harness.TracksAsync("Christmas"));
        Assert.Equal(SchemeRefusal.NameTaken, taken.Refusal);
        Assert.Equal(
            [
                $"{Path.Combine(schemes, ".Hidden")} is no ambient scheme. A scheme's name cannot start or end with a space or a dot.",
                $"{Path.Combine(schemes, "Twin")} is no ambient scheme. Another folder of the schemes has its name, ignoring case.",
                $"{Path.Combine(schemes, "twin")} is no ambient scheme. Another folder of the schemes has its name, ignoring case.",
            ],
            log.Warnings().Order(StringComparer.Ordinal)
        );
    }

    [Theory]
    [InlineData("""{"scheme":"Easter"}""", "names the scheme Easter, and no scheme has that name")]
    [InlineData("""{"scheme":1}""", "holds no JSON object of a string scheme")]
    [InlineData("""["Default"]""", "holds no JSON object of a string scheme")]
    [InlineData("Default", "holds no JSON: ")]
    public async Task A_record_that_names_no_scheme_leaves_none_active_until_one_is_set_is_logged_and_the_players_find_no_track(
        string record,
        string why
    )
    {
        using var log = ServerLog.Capture();
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            var enabled = Directory.CreateDirectory(Path.Combine(dataDirectory, "ambient", "schemes", Default, "enabled")).FullName;
            await File.WriteAllBytesAsync(
                Path.Combine(enabled, "Rain.wav"),
                await Tracks.WhiteNoiseAsync("wav", Length),
                Cancellation
            );
            var path = Path.Combine(dataDirectory, "ambient", "active.json");
            await File.WriteAllTextAsync(path, record, Cancellation);

            await using var harness = await ServerHarness.StartAsync(
                new Dictionary<string, string?> { ["DATA_DIR"] = dataDirectory }
            );
            var toilet = await harness.AddToiletAsync("0x0b0001");
            var token = harness.UserToken();

            Assert.Equal([new Scheme(Default, false)], await harness.SchemesAsync());
            Assert.StartsWith($"No ambient scheme is active: {path} {why}", Assert.Single(log.Warnings()));
            using (var picked = await harness.StartAmbientAsync(token, toilet.DeviceId))
                Assert.Equal("No track is set to Ambient.", await TrackApi.ReadProblemDetailAsync(picked));
            using (var named = await harness.StartAmbientAsync(token, toilet.DeviceId, "Rain"))
                Assert.Equal("There is no track named 'Rain'.", await TrackApi.ReadProblemDetailAsync(named));
            Assert.Equal(record, await File.ReadAllTextAsync(path, Cancellation));
            // Not even a scheme made under the name the record holds.
            await harness.MakeSchemeAsync("Easter");
            Assert.Equal([new Scheme(Default, false), new Scheme("Easter", false)], await harness.SchemesAsync());

            await harness.SetActiveAsync(Default);
            Assert.Equal("Rain", await harness.PlayAmbientAsync(toilet));
        }
        finally
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    private static Task<ServerHarness> RestartAsync(ServerHarness first) =>
        ServerHarness.StartAsync(new Dictionary<string, string?> { ["DATA_DIR"] = first.DataDirectory });

    private static async Task<JsonNode?> ActiveRecordAsync(string dataDirectory) =>
        JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(dataDirectory, "ambient", "active.json"), Cancellation));
}
