using IntercomServer.Tests.Harness;

namespace IntercomServer.Tests;

/// <summary>
/// The move of the tracks from before schemes, a folder per state directly under
/// <c>&lt;DATA_DIR&gt;/ambient</c>, into the scheme Default, at the server's start: every file and
/// folder in them is renamed into the same state's folder of Default, keeping its bytes and its
/// name, the files that are no track among them, and Default is active where the volume holds no
/// record of the active scheme. It never overwrites: a file whose name Default already holds stays
/// where it is, logged. It finishes a move that stopped part-way, and one after a rollback to the
/// image that kept those folders, which leaves the scheme active before it active. No scheme's
/// folder is taken for that layout. The start logs what the move took, and at every start which
/// scheme is active and what its folders hold.
/// </summary>
public sealed class SchemeMoveTests
{
    private const string Default = TrackStore.DefaultScheme;

    private static readonly TimeSpan Length = TimeSpan.FromSeconds(1);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Today_s_tracks_move_into_the_scheme_Default_the_active_one_every_file_under_its_name_in_its_state()
    {
        using var log = ServerLog.Capture();
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            var ambient = Path.Combine(dataDirectory, "ambient");
            var recording = await Tracks.RecordingAsync("m4a", Length);
            (string Folder, string Name, byte[] Content)[] seeded =
            [
                ("enabled", "Rain on the skylight.m4a", recording),
                ("enabled", "Notes.txt", Tracks.Noise()),
                ("enabled", ".Hidden.m4a", recording),
                ("occasional", "Owl.wav", await Tracks.RecordingAsync("wav", Length)),
                ("disabled", "Kids singing.mp3", await Tracks.RecordingAsync("mp3", Length)),
            ];
            foreach (var (folder, name, content) in seeded)
            {
                Directory.CreateDirectory(Path.Combine(ambient, folder));
                await File.WriteAllBytesAsync(Path.Combine(ambient, folder, name), content, Cancellation);
            }
            Directory.CreateDirectory(Path.Combine(ambient, "enabled", "Old"));
            await File.WriteAllBytesAsync(Path.Combine(ambient, "enabled", "Old", "Rain.m4a"), recording, Cancellation);

            await using (var harness = await StartAsync(dataDirectory))
            {
                var warnings = log.Warnings();

                Assert.Empty(warnings);
                Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
                Assert.Equal(
                    [
                        ("Kids singing", TrackState.Disabled),
                        ("Owl", TrackState.Occasional),
                        ("Rain on the skylight", TrackState.Ambient),
                    ],
                    (await harness.TracksAsync()).Select(track => (track.Name, track.State))
                );
            }

            var scheme = Path.Combine(ambient, "schemes", Default);
            foreach (var (folder, name, content) in seeded)
                Assert.Equal(content, await File.ReadAllBytesAsync(Path.Combine(scheme, folder, name), Cancellation));
            Assert.Equal(recording, await File.ReadAllBytesAsync(Path.Combine(scheme, "enabled", "Old", "Rain.m4a"), Cancellation));
            Assert.Equal([".Hidden.m4a", "Notes.txt", "Old", "Rain on the skylight.m4a"], Entries(Path.Combine(scheme, "enabled")));
            Assert.Equal(["Owl.wav"], Entries(Path.Combine(scheme, "occasional")));
            Assert.Equal(["Kids singing.mp3"], Entries(Path.Combine(scheme, "disabled")));
            Assert.Equal([".incoming", "active.json", "schemes"], Entries(ambient));

            var started = log.Messages<TrackStore>();
            Assert.Contains(
                "Moved today's ambient tracks into the scheme Default: 4 from enabled/, 1 from occasional/ and 1 from disabled/",
                started
            );
            Assert.Single(
                started,
                message => message.StartsWith("Found ffprobe ") && message.EndsWith($"; the ambient tracks are in {ambient}")
            );
            Assert.Contains("The ambient scheme Default is active: enabled/ holds 3 files, occasional/ 1 and disabled/ 1", started);

            // The next start finds nothing to move, and says again what is active.
            await using (await StartAsync(dataDirectory)) { }

            var restarted = log.Messages<TrackStore>();
            Assert.Single(restarted, message => message.StartsWith("Moved today's ambient tracks"));
            Assert.Equal(
                2,
                restarted.Count(message =>
                    message == "The ambient scheme Default is active: enabled/ holds 3 files, occasional/ 1 and disabled/ 1"
                )
            );
        }
        finally
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task A_volume_of_today_without_an_occasional_folder_moves_into_Default_with_all_three_state_folders()
    {
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            var ambient = Path.Combine(dataDirectory, "ambient");
            var recording = await Tracks.RecordingAsync("m4a", Length);
            Directory.CreateDirectory(Path.Combine(ambient, "enabled"));
            Directory.CreateDirectory(Path.Combine(ambient, "disabled"));
            await File.WriteAllBytesAsync(Path.Combine(ambient, "enabled", "Rain.m4a"), recording, Cancellation);
            await File.WriteAllBytesAsync(Path.Combine(ambient, "disabled", "Snow.m4a"), recording, Cancellation);

            await using var harness = await StartAsync(dataDirectory);

            var scheme = Path.Combine(ambient, "schemes", Default);
            Assert.Equal(
                [("Rain", TrackState.Ambient), ("Snow", TrackState.Disabled)],
                (await harness.TracksAsync()).Select(track => (track.Name, track.State))
            );
            Assert.Equal(["Rain.m4a"], Entries(Path.Combine(scheme, "enabled")));
            Assert.Empty(Entries(Path.Combine(scheme, "occasional")));
            Assert.Equal(["Snow.m4a"], Entries(Path.Combine(scheme, "disabled")));
            Assert.Equal([".incoming", "active.json", "schemes"], Entries(ambient));
        }
        finally
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task A_move_that_stopped_part_way_finishes_at_the_next_start()
    {
        using var log = ServerLog.Capture();
        var dataDirectory = Directory.CreateTempSubdirectory("intercom-server-tests-").FullName;
        try
        {
            var ambient = Path.Combine(dataDirectory, "ambient");
            var scheme = Path.Combine(ambient, "schemes", Default);
            var rain = await Tracks.RecordingAsync("m4a", Length);
            var snow = await Tracks.RecordingAsync("wav", Length);
            var owl = await Tracks.RecordingAsync("mp3", Length);
            // Default made, Rain moved, and the start stopped before the rest and the record.
            foreach (var folder in new[] { "enabled", "occasional", "disabled" })
            {
                Directory.CreateDirectory(Path.Combine(scheme, folder));
                Directory.CreateDirectory(Path.Combine(ambient, folder));
            }
            await File.WriteAllBytesAsync(Path.Combine(scheme, "enabled", "Rain.m4a"), rain, Cancellation);
            await File.WriteAllBytesAsync(Path.Combine(ambient, "enabled", "Snow.wav"), snow, Cancellation);
            await File.WriteAllBytesAsync(Path.Combine(ambient, "occasional", "Owl.mp3"), owl, Cancellation);

            await using var harness = await StartAsync(dataDirectory);

            Assert.Equal([new Scheme(Default, true)], await harness.SchemesAsync());
            Assert.Equal(
                [("Owl", TrackState.Occasional), ("Rain", TrackState.Ambient), ("Snow", TrackState.Ambient)],
                (await harness.TracksAsync()).Select(track => (track.Name, track.State))
            );
            Assert.Equal(rain, await File.ReadAllBytesAsync(Path.Combine(scheme, "enabled", "Rain.m4a"), Cancellation));
            Assert.Equal(snow, await File.ReadAllBytesAsync(Path.Combine(scheme, "enabled", "Snow.wav"), Cancellation));
            Assert.Equal(owl, await File.ReadAllBytesAsync(Path.Combine(scheme, "occasional", "Owl.mp3"), Cancellation));
            Assert.Equal([".incoming", "active.json", "schemes"], Entries(ambient));
            Assert.Contains(
                "Moved today's ambient tracks into the scheme Default: 1 from enabled/, 1 from occasional/ and 0 from disabled/",
                log.Messages<TrackStore>()
            );
            Assert.Empty(log.Warnings());
        }
        finally
        {
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    [Fact]
    public async Task A_move_after_a_rollback_finishes_overwrites_nothing_and_leaves_the_scheme_active_before_it_active()
    {
        using var log = ServerLog.Capture();
        await using var first = await ServerHarness.StartAsync();
        var rain = await Tracks.WhiteNoiseAsync("wav", Length, seed: 1);
        var hail = await Tracks.WhiteNoiseAsync("wav", Length, seed: 2);
        var rainAgain = await Tracks.RecordingAsync("mp3", Length);
        await first.UploadAsync("Rain", rain);
        await first.MakeSchemeAsync("Christmas");
        await first.UploadAsync("Bells", await Tracks.RecordingAsync("wav", Length), "Christmas");
        await first.SetActiveAsync("Christmas");
        await first.StopServerAsync();

        // The image from before schemes ran on the volume: it made its folders afresh, took two
        // uploads, and wrote settings.json whole from the occasional loudness alone.
        var ambient = first.AmbientDirectory();
        foreach (var folder in new[] { "enabled", "occasional", "disabled", ".incoming" })
            Directory.CreateDirectory(Path.Combine(ambient, folder));
        await File.WriteAllBytesAsync(Path.Combine(ambient, "enabled", "Hail.wav"), hail, Cancellation);
        await File.WriteAllBytesAsync(Path.Combine(ambient, "disabled", "RAIN.mp3"), rainAgain, Cancellation);
        await File.WriteAllTextAsync(
            Path.Combine(first.DataDirectory, "settings.json"),
            """{"occasional_loudness":-30}""",
            Cancellation
        );

        await using var second = await StartAsync(first.DataDirectory);

        Assert.Equal([new Scheme("Christmas", true), new Scheme(Default, false)], await second.SchemesAsync());
        Assert.Equal(["Bells"], (await second.TracksAsync("Christmas")).Select(track => track.Name));
        Assert.Equal(
            [("Hail", TrackState.Ambient), ("Rain", TrackState.Ambient)],
            (await second.TracksAsync()).Select(track => (track.Name, track.State))
        );
        Assert.Equal(["Hail.wav", "Rain.wav"], first.AmbientFiles("enabled"));
        Assert.Equal(hail, await File.ReadAllBytesAsync(Path.Combine(first.SchemeDirectory(), "enabled", "Hail.wav"), Cancellation));
        Assert.Equal(rain, await File.ReadAllBytesAsync(Path.Combine(first.SchemeDirectory(), "enabled", "Rain.wav"), Cancellation));
        Assert.Empty(first.AmbientFiles("disabled"));
        Assert.Equal(rainAgain, await File.ReadAllBytesAsync(Path.Combine(ambient, "disabled", "RAIN.mp3"), Cancellation));
        Assert.Equal([".incoming", "active.json", "disabled", "schemes"], Entries(ambient));
        Assert.Equal(
            [
                $"{Path.Combine(ambient, "disabled", "RAIN.mp3")} stays where it is: the ambient scheme Default already holds a file of its name, ignoring case and extension",
            ],
            log.Warnings()
        );
        Assert.Contains(
            "Moved today's ambient tracks into the scheme Default: 1 from enabled/, 0 from occasional/ and 0 from disabled/",
            log.Messages<TrackStore>()
        );
        (await second.RetainedAsync(OccasionalSounds.StateTopic)).AssertIs(OccasionalSounds.StateTopic, OccasionalSounds.State(-30));
    }

    [Fact]
    public async Task No_scheme_s_folder_is_taken_for_today_s_layout_whatever_the_scheme_is_called()
    {
        using var log = ServerLog.Capture();
        await using var first = await ServerHarness.StartAsync();
        string[] named = ["enabled", "occasional", "disabled", "schemes"];
        var recording = await Tracks.RecordingAsync("wav", Length);
        await first.UploadAsync("Rain", recording);
        foreach (var scheme in named)
        {
            await first.MakeSchemeAsync(scheme);
            await first.UploadAsync("Rain", recording, scheme);
        }
        await first.StopServerAsync();

        await using var second = await StartAsync(first.DataDirectory);

        Assert.Equal(
            [
                new Scheme(Default, true),
                new Scheme("disabled", false),
                new Scheme("enabled", false),
                new Scheme("occasional", false),
                new Scheme("schemes", false),
            ],
            await second.SchemesAsync()
        );
        foreach (var scheme in named.Append(Default))
        {
            Assert.Equal(["Rain"], (await second.TracksAsync(scheme)).Select(track => track.Name));
            Assert.Equal(["Rain.wav"], first.AmbientFiles("enabled", scheme));
        }
        Assert.DoesNotContain(log.Messages<TrackStore>(), message => message.StartsWith("Moved today's ambient tracks"));
        Assert.Equal([".incoming", "active.json", "schemes"], Entries(first.AmbientDirectory()));
    }

    private static Task<ServerHarness> StartAsync(string dataDirectory) =>
        ServerHarness.StartAsync(new Dictionary<string, string?> { ["DATA_DIR"] = dataDirectory });

    // The names of the files and folders in folder, sorted.
    private static string[] Entries(string folder) =>
        Directory.GetFileSystemEntries(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal).ToArray();
}
