using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace IntercomServer;

/// <summary>
/// A track's state, kept as the folder its file is in. A start of ambient sound that names no
/// track picks among the <see cref="Ambient"/> ones; one that names a track plays it in any state.
/// The occasional player plays the <see cref="Occasional"/> ones.
/// </summary>
internal enum TrackState
{
    /// <summary>In the folder <c>enabled/</c>.</summary>
    Ambient,

    /// <summary>In the folder <c>occasional/</c>.</summary>
    Occasional,

    /// <summary>In the folder <c>disabled/</c>.</summary>
    Disabled,
}

/// <summary>
/// An ambient track: a file in its scheme's folder of its <paramref name="State"/>, named by its
/// file name without its extension, lasting <paramref name="Duration"/> as ffprobe reads it.
/// </summary>
internal sealed record Track(string Name, TrackState State, TimeSpan Duration, string Path);

/// <summary>Why the store refused an upload, a change or a delete of a track.</summary>
internal enum TrackRefusal
{
    /// <summary>The name breaks the rules a track's name keeps.</summary>
    InvalidName,

    /// <summary>No scheme has the scheme's name, or no track of the scheme the track's.</summary>
    NotFound,

    /// <summary>A file in any of the scheme's folders has the name, ignoring case and extension.</summary>
    NameTaken,

    /// <summary>ffprobe finds no audio the server can play in the file.</summary>
    NotAudio,

    /// <summary>The file lasts longer than <see cref="TrackConfiguration.MaxDuration"/>.</summary>
    TooLong,

    /// <summary>The file holds more than <see cref="TrackConfiguration.MaxBytes"/>.</summary>
    TooLarge,
}

/// <summary>
/// What an upload, a change or a delete did: the track as it left it, or, with
/// <see cref="Track"/> null, what the store refused and a sentence saying why.
/// </summary>
internal sealed record TrackResult(Track? Track, TrackRefusal? Refusal, string? Detail)
{
    public static TrackResult Done(Track track) => new(track, null, null);

    public static TrackResult Refused(TrackRefusal refusal, string detail) => new(null, refusal, detail);
}

/// <summary>
/// A scheme: a named set of ambient tracks. The <paramref name="Active"/> one is the scheme the
/// players pick from.
/// </summary>
internal sealed record Scheme(string Name, bool Active);

/// <summary>Why the store refused to make, change or delete a scheme.</summary>
internal enum SchemeRefusal
{
    /// <summary>The name breaks the rules a scheme's name keeps, a track name's.</summary>
    InvalidName,

    /// <summary>No scheme has the name.</summary>
    NotFound,

    /// <summary>A folder of the schemes has the name, ignoring case.</summary>
    NameTaken,

    /// <summary>The scheme is the active one, which is not deleted.</summary>
    Active,
}

/// <summary>
/// What making, changing or deleting a scheme did: the scheme as it left it, or, with
/// <see cref="Scheme"/> null, what the store refused and a sentence saying why.
/// </summary>
internal sealed record SchemeResult(Scheme? Scheme, SchemeRefusal? Refusal, string? Detail)
{
    public static SchemeResult Done(Scheme scheme) => new(scheme, null, null);

    public static SchemeResult Refused(SchemeRefusal refusal, string detail) => new(null, refusal, detail);
}

/// <summary>
/// The ambient tracks, files under <c>&lt;DATA_DIR&gt;/ambient</c>, held in schemes. A scheme is a
/// folder of <c>schemes/</c> named by its name, and holds its tracks in the folder of their
/// <see cref="TrackState"/>: <c>enabled/</c>, <c>occasional/</c> and <c>disabled/</c>. Uploads in
/// progress are under <c>.incoming/</c>, and <c>active.json</c> names the active scheme, the one
/// the players pick from. A name, a scheme's or a track's, is 1 to <see cref="MaxNameLength"/>
/// characters, with none of <c>/ \ : * ? " &lt; &gt; |</c>, no control characters and no leading
/// or trailing space or dot. A scheme's is unique among the schemes, and a track's within its
/// scheme across the three folders, ignoring case and, a track's, extension. Every change runs
/// under one lock, with the lists, the players' picks and the last step of an upload. The folders
/// are the data volume's, which the operator can write by hand: a folder of <c>schemes/</c> is a
/// scheme only when its name keeps the rules and no other has it, and a file of a scheme's folders
/// is a track only when its name keeps the rules, no other file of the scheme has it, and ffprobe
/// reads audio in it.
/// </summary>
internal sealed class TrackStore(DataConfiguration data, TrackConfiguration configuration, AudioProbe probe)
    : IHostedService
{
    /// <summary>The most characters a track's or a scheme's name holds.</summary>
    public const int MaxNameLength = 80;

    /// <summary>
    /// The scheme the tracks from before schemes move into, and the one a volume with none gets.
    /// </summary>
    public const string DefaultScheme = "Default";

    private static readonly ILogger Logger = Log.ForContext<TrackStore>();

    private static readonly SearchValues<char> ForbiddenInNames = SearchValues.Create("/\\:*?\"<>|");

    // The name active.json names the active scheme by.
    private const string ActiveSchemeName = "scheme";

    private readonly string _directory = Path.GetFullPath(Path.Combine(data.Directory, "ambient"));

    // Every upload this store stages is named with this prefix, so its start tells an upload in
    // progress, which the web host takes before the start runs, from one an earlier process left.
    private readonly string _session = $"{Guid.NewGuid():N}-";

    private readonly SemaphoreSlim _lock = new(1, 1);

    // Under the lock: what ffprobe found in each file of the schemes' folders, by path, with the
    // file's modification time when it was probed; the files and the folders the log has named as
    // no track and no scheme; and the name active.json holds, or null when it names no scheme.
    private Dictionary<string, (DateTime Modified, Probed Probed)> _probed = new();
    private HashSet<string> _leftOut = new();
    private HashSet<string> _leftOutSchemes = new();
    private string? _active;

    /// <summary>
    /// Raised, under the store's lock, as another scheme is set active, ahead of the set's return:
    /// the players' next pick is of it. A handler must neither block nor throw, nor call the store.
    /// </summary>
    public event EventHandler? ActiveSchemeChanged;

    private string SchemesDirectory => Path.Combine(_directory, "schemes");

    private string IncomingDirectory => Path.Combine(_directory, ".incoming");

    private string ActivePath => Path.Combine(_directory, "active.json");

    /// <summary>
    /// Stops the start on an ffprobe that is missing: nothing else in a start runs it, so the server
    /// would otherwise read as healthy until the first upload. Moves the tracks from before schemes,
    /// in the three state folders directly under <c>ambient/</c>, into the scheme
    /// <see cref="DefaultScheme"/>, and makes it active where <c>active.json</c> is missing, or where
    /// no scheme is left. Deletes the uploads an earlier process left unfinished.
    /// </summary>
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var version = await probe.VersionAsync(cancellationToken);

        Directory.CreateDirectory(SchemesDirectory);
        Directory.CreateDirectory(IncomingDirectory);

        SchemeFolder? active;
        await _lock.WaitAsync(cancellationToken);
        try
        {
            MoveTodaysTracks();

            if (!File.Exists(ActivePath) || Schemes().Count == 0)
            {
                var made = Find(Schemes(), DefaultScheme) ?? MakeScheme(DefaultScheme);
                await WriteActiveAsync(made.Name, cancellationToken);
            }

            _active = await ReadActiveAsync(cancellationToken);
            active = Active(Schemes());
            if (active == null && _active != null)
                Logger.Warning(
                    "No ambient scheme is active: {Path} names the scheme {Scheme}, and no scheme has that name",
                    ActivePath,
                    _active
                );
            // None is active until one is set, a scheme made later under the name included.
            _active = active?.Name;
        }
        finally
        {
            _lock.Release();
        }

        var unfinished = Directory
            .EnumerateFiles(IncomingDirectory)
            .Where(staged => !Path.GetFileName(staged).StartsWith(_session, StringComparison.Ordinal))
            .ToList();
        foreach (var staged in unfinished)
            File.Delete(staged);
        if (unfinished.Count > 0)
            Logger.Information("Deleted {Count} uploads an earlier process left unfinished.", unfinished.Count);

        Logger.Information("Found ffprobe {Version}; the ambient tracks are in {Directory}", version, _directory);

        if (active != null)
        {
            var held = Enum.GetValues<TrackState>()
                .Select(state => Directory.Exists(FolderOf(active, state)) ? Directory.GetFiles(FolderOf(active, state)).Length : 0)
                .ToArray();
            Logger.Information(
                "The ambient scheme {Scheme} is active: enabled/ holds {Ambient} files, occasional/ {Occasional} and disabled/ {Disabled}",
                active.Name,
                held[0],
                held[1],
                held[2]
            );
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>The schemes, sorted by name, ignoring case.</summary>
    public async Task<IReadOnlyList<Scheme>> ListSchemesAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var schemes = Schemes();
            var active = Active(schemes);
            return schemes.Select(scheme => new Scheme(scheme.Name, scheme == active)).ToList();
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The scheme named <paramref name="name"/>, ignoring case, or null with none.</summary>
    public async Task<Scheme?> FindSchemeAsync(string name, CancellationToken cancellationToken) =>
        (await ListSchemesAsync(cancellationToken)).FirstOrDefault(scheme =>
            string.Equals(scheme.Name, name, StringComparison.OrdinalIgnoreCase)
        );

    /// <summary>Makes the scheme <paramref name="name"/>, empty and not active.</summary>
    public async Task<SchemeResult> MakeSchemeAsync(string name, CancellationToken cancellationToken)
    {
        if (BrokenNameRule(name, "scheme") is { } broken)
            return SchemeResult.Refused(SchemeRefusal.InvalidName, broken);

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (SchemeHolder(name, except: null) is { } holder)
                return SchemeTaken(name, holder);

            MakeScheme(name);
            Logger.Information("Made the ambient scheme {Scheme}.", name);

            return SchemeResult.Done(new Scheme(name, false));
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Renames the scheme named <paramref name="name"/> to <paramref name="rename"/>, left as it is
    /// when null, and, with <paramref name="activate"/>, sets it active, so the scheme active
    /// before it no longer is, from the players' next pick. A rename of the active scheme keeps it
    /// active.
    /// </summary>
    public async Task<SchemeResult> UpdateSchemeAsync(
        string name,
        string? rename,
        bool activate,
        CancellationToken cancellationToken
    )
    {
        if (rename != null && BrokenNameRule(rename, "scheme") is { } broken)
            return SchemeResult.Refused(SchemeRefusal.InvalidName, broken);

        await _lock.WaitAsync(cancellationToken);
        try
        {
            var schemes = Schemes();
            if (Find(schemes, name) is not { } scheme)
                return SchemeNotFound(name);

            if (rename != null && SchemeHolder(rename, except: scheme.Path) is { } holder)
                return SchemeTaken(rename, holder);

            var wasActive = scheme == Active(schemes);
            var renamed = scheme with { Name = rename ?? scheme.Name, Path = Path.Combine(SchemesDirectory, rename ?? scheme.Name) };
            if (renamed.Path != scheme.Path)
            {
                Directory.Move(scheme.Path, renamed.Path);
                Rekey(scheme.Path, renamed.Path);
                Logger.Information("Renamed the ambient scheme {From} to {To}.", scheme.Name, renamed.Name);
            }

            var active = wasActive || activate;
            if (active && renamed.Name != _active)
                await WriteActiveAsync(renamed.Name, cancellationToken);

            if (activate && !wasActive)
            {
                Logger.Information("The ambient scheme {Scheme} is active, from the players' next pick.", renamed.Name);
                ActiveSchemeChanged?.Invoke(this, EventArgs.Empty);
            }

            return SchemeResult.Done(new Scheme(renamed.Name, active));
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Deletes the scheme named <paramref name="name"/> and every track in it, its folder with
    /// every file in it. The active scheme is not deleted.
    /// </summary>
    public async Task<SchemeResult> DeleteSchemeAsync(string name, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            var schemes = Schemes();
            if (Find(schemes, name) is not { } scheme)
                return SchemeNotFound(name);

            if (scheme == Active(schemes))
                return SchemeResult.Refused(
                    SchemeRefusal.Active,
                    $"The scheme '{scheme.Name}' is the active one. Set another scheme active first."
                );

            var files = Directory.GetFiles(scheme.Path, "*", SearchOption.AllDirectories).Length;
            Directory.Delete(scheme.Path, recursive: true);
            Forget(scheme.Path);
            Logger.Information("Deleted the ambient scheme {Scheme} and the {Count} files in it.", scheme.Name, files);

            return SchemeResult.Done(new Scheme(scheme.Name, false));
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The tracks of the scheme named <paramref name="scheme"/>, sorted by name, ignoring case; null
    /// when no scheme has the name.
    /// </summary>
    public async Task<IReadOnlyList<Track>?> ListAsync(string scheme, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return Find(Schemes(), scheme) is { } found ? await TracksAsync(found, cancellationToken) : null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The track named <paramref name="name"/> of the scheme named <paramref name="scheme"/>, each
    /// ignoring case, with its file open for reading, or null with none. The file reads on as it
    /// was opened when the track is renamed, moved or deleted meanwhile.
    /// </summary>
    public async Task<(Track Track, FileStream Audio)?> OpenAsync(
        string scheme,
        string name,
        CancellationToken cancellationToken
    )
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            return Find(Schemes(), scheme) is { } found && Find(await TracksAsync(found, cancellationToken), name) is { } track
                ? (track, Open(track))
                : null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// The track <paramref name="choose"/> picks from the active scheme's tracks, sorted by name,
    /// ignoring case, with its file open for reading, or null when it picks none. With no scheme
    /// active, it picks from none. It picks under the store's lock, so the track it picks is the
    /// one opened. The file reads on as <see cref="OpenAsync(string, string, CancellationToken)"/>'s
    /// does.
    /// </summary>
    public async Task<(Track Track, FileStream Audio)?> OpenActiveAsync(
        Func<IReadOnlyList<Track>, Track?> choose,
        CancellationToken cancellationToken
    )
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            List<Track> tracks = Active(Schemes()) is { } active ? await TracksAsync(active, cancellationToken) : [];
            return choose(tracks) is { } track ? (track, Open(track)) : null;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Adds <paramref name="content"/> to the scheme named <paramref name="scheme"/> as an Ambient
    /// track named <paramref name="name"/>, in the extension its format is named by. It is written
    /// under <c>.incoming</c>, probed, and only then renamed into the scheme's <c>enabled/</c>, so a
    /// half-written upload is never a track.
    /// </summary>
    public async Task<TrackResult> UploadAsync(
        string scheme,
        string name,
        Stream content,
        CancellationToken cancellationToken
    )
    {
        if (BrokenNameRule(name, "track") is { } broken)
            return TrackResult.Refused(TrackRefusal.InvalidName, broken);

        var staged = Path.Combine(IncomingDirectory, $"{_session}{Guid.NewGuid():N}");
        try
        {
            await using (var file = new FileStream(staged, FileMode.CreateNew, FileAccess.Write))
            {
                if (!await CopyWithinLimitAsync(content, file, cancellationToken))
                    return TrackResult.Refused(
                        TrackRefusal.TooLarge,
                        $"A track's file holds at most {configuration.MaxBytes} bytes, and this one holds more."
                    );

                file.Flush(flushToDisk: true);
            }

            var probed = await probe.ProbeAsync(staged, cancellationToken);
            if (probed is NotAudio notAudio)
                return TrackResult.Refused(TrackRefusal.NotAudio, NotAudioDetail(notAudio));

            var audio = (ProbedAudio)probed;
            if (audio.Duration > configuration.MaxDuration)
                return TrackResult.Refused(
                    TrackRefusal.TooLong,
                    $"A track lasts at most {Seconds(configuration.MaxDuration)} s, and this one lasts {Seconds(audio.Duration)} s."
                );

            await _lock.WaitAsync(cancellationToken);
            try
            {
                if (Find(Schemes(), scheme) is not { } found)
                    return NoScheme(scheme);

                if (Holder(found, name, except: null) is { } holder)
                    return Taken(found, name, holder);

                var folder = Directory.CreateDirectory(FolderOf(found, TrackState.Ambient)).FullName;
                var path = Path.Combine(folder, $"{name}.{audio.Extension}");
                File.Move(staged, path);
                _probed[path] = (File.GetLastWriteTimeUtc(path), audio);

                Logger.Information(
                    "Added the ambient track {Track}, {Seconds} s.",
                    Relative(path),
                    Seconds(audio.Duration)
                );

                return TrackResult.Done(new Track(name, TrackState.Ambient, audio.Duration, path));
            }
            finally
            {
                _lock.Release();
            }
        }
        finally
        {
            File.Delete(staged);
        }
    }

    /// <summary>
    /// Renames the track named <paramref name="name"/> of the scheme named <paramref name="scheme"/>
    /// to <paramref name="rename"/>, a rename in its folder, and moves it to the scheme's folder of
    /// <paramref name="state"/>; either left null is left as it is.
    /// </summary>
    public async Task<TrackResult> UpdateAsync(
        string scheme,
        string name,
        string? rename,
        TrackState? state,
        CancellationToken cancellationToken
    )
    {
        if (rename != null && BrokenNameRule(rename, "track") is { } broken)
            return TrackResult.Refused(TrackRefusal.InvalidName, broken);

        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (Find(Schemes(), scheme) is not { } found)
                return NoScheme(scheme);

            if (Find(await TracksAsync(found, cancellationToken), name) is not { } track)
                return NotFound(name);

            if (rename != null && Holder(found, rename, except: track.Path) is { } holder)
                return Taken(found, rename, holder);

            var newName = rename ?? track.Name;
            var newState = state ?? track.State;
            var path = Path.Combine(FolderOf(found, newState), newName + Path.GetExtension(track.Path));

            if (path != track.Path)
            {
                Directory.CreateDirectory(FolderOf(found, newState));
                File.Move(track.Path, path);
                _probed[path] = _probed[track.Path];
                _probed.Remove(track.Path);

                Logger.Information(
                    "Moved the ambient track {From} to {To}.",
                    Relative(track.Path),
                    Relative(path)
                );
            }

            return TrackResult.Done(track with { Name = newName, State = newState, Path = path });
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Deletes the track named <paramref name="name"/> of the scheme named <paramref name="scheme"/>.</summary>
    public async Task<TrackResult> DeleteAsync(string scheme, string name, CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken);
        try
        {
            if (Find(Schemes(), scheme) is not { } found)
                return NoScheme(scheme);

            if (Find(await TracksAsync(found, cancellationToken), name) is not { } track)
                return NotFound(name);

            File.Delete(track.Path);
            _probed.Remove(track.Path);

            Logger.Information("Deleted the ambient track {Track}.", Relative(track.Path));

            return TrackResult.Done(track);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>The track of <paramref name="tracks"/> named <paramref name="name"/>, ignoring case, or null.</summary>
    public static Track? Find(IReadOnlyList<Track> tracks, string name) =>
        tracks.FirstOrDefault(track => string.Equals(track.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>The refusal of a call naming <paramref name="name"/>, which no track has.</summary>
    public static TrackResult NotFound(string name) =>
        TrackResult.Refused(TrackRefusal.NotFound, $"There is no track named '{name}'.");

    /// <summary>The refusal of a call naming the scheme <paramref name="scheme"/>, which no scheme has.</summary>
    public static TrackResult NoScheme(string scheme) =>
        TrackResult.Refused(TrackRefusal.NotFound, $"There is no scheme named '{scheme}'.");

    // Under the lock: moves every file and folder of the state folders from before schemes,
    // directly under ambient/, into the same state's folder of the scheme Default, made when there
    // is something to move and no scheme has its name. It renames, so a file keeps its bytes, its
    // name and its state, and it never overwrites: a file whose name, ignoring case and extension,
    // Default held before stays where it is. A folder left empty goes, so a start that stopped
    // part-way, and one after a rollback to the image that kept them, finish what they find.
    private void MoveTodaysTracks()
    {
        var todays = Enum.GetValues<TrackState>()
            .Select(state => (State: state, Folder: Path.Combine(_directory, FolderName(state))))
            .Where(today => Directory.Exists(today.Folder))
            .ToList();

        var entries = todays
            .SelectMany(today => Directory.EnumerateFileSystemEntries(today.Folder).Select(path => (today.State, Path: path)))
            .ToList();
        if (entries.Count > 0)
        {
            var scheme = Find(Schemes(), DefaultScheme) ?? MakeScheme(DefaultScheme);
            var held = Enum.GetValues<TrackState>()
                .Where(state => Directory.Exists(FolderOf(scheme, state)))
                .SelectMany(state => Directory.EnumerateFileSystemEntries(FolderOf(scheme, state)))
                .Select(Path.GetFileNameWithoutExtension)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var moved = new int[Enum.GetValues<TrackState>().Length];
            foreach (var (state, path) in entries)
            {
                if (held.Contains(Path.GetFileNameWithoutExtension(path)))
                {
                    Logger.Warning(
                        "{Path} stays where it is: the ambient scheme {Scheme} already holds a file of its name, ignoring case and extension",
                        path,
                        scheme.Name
                    );
                    continue;
                }

                var destination = Path.Combine(Directory.CreateDirectory(FolderOf(scheme, state)).FullName, Path.GetFileName(path));
                if (Directory.Exists(path))
                    Directory.Move(path, destination);
                else
                    File.Move(path, destination);
                moved[(int)state]++;
            }

            Logger.Information(
                "Moved today's ambient tracks into the scheme {Scheme}: {Ambient} from enabled/, {Occasional} from occasional/ and {Disabled} from disabled/",
                scheme.Name,
                moved[(int)TrackState.Ambient],
                moved[(int)TrackState.Occasional],
                moved[(int)TrackState.Disabled]
            );
        }

        foreach (var (_, folder) in todays)
        {
            if (!Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
    }

    // Under the lock: the folder of a new scheme named name, with its three state folders.
    private SchemeFolder MakeScheme(string name)
    {
        var scheme = new SchemeFolder(name, Path.Combine(SchemesDirectory, name));
        foreach (var state in Enum.GetValues<TrackState>())
            Directory.CreateDirectory(FolderOf(scheme, state));
        return scheme;
    }

    // Under the lock: the schemes, sorted by name, ignoring case.
    private List<SchemeFolder> Schemes()
    {
        var leftOut = new HashSet<string>();
        var schemes = new List<SchemeFolder>();

        foreach (
            var named in Directory
                .EnumerateDirectories(SchemesDirectory)
                .Select(path => new SchemeFolder(Path.GetFileName(path), path))
                .GroupBy(folder => folder.Name, StringComparer.OrdinalIgnoreCase)
        )
        {
            if (named.Count() > 1)
            {
                foreach (var folder in named)
                    LeaveOut(folder.Path, "Another folder of the schemes has its name, ignoring case.");
                continue;
            }

            var scheme = named.Single();
            if (BrokenNameRule(scheme.Name, "scheme") is { } broken)
            {
                LeaveOut(scheme.Path, broken);
                continue;
            }

            schemes.Add(scheme);
        }

        _leftOutSchemes = leftOut;

        return schemes.OrderBy(scheme => scheme.Name, StringComparer.OrdinalIgnoreCase).ToList();

        void LeaveOut(string path, string why)
        {
            leftOut.Add(path);
            if (!_leftOutSchemes.Contains(path))
                Logger.Warning("{Path} is no ambient scheme. {Why}", path, why);
        }
    }

    // Under the lock: the scheme active.json names, or null when it names none of schemes.
    private SchemeFolder? Active(List<SchemeFolder> schemes) => _active is { } active ? Find(schemes, active) : null;

    private static SchemeFolder? Find(List<SchemeFolder> schemes, string name) =>
        schemes.FirstOrDefault(scheme => string.Equals(scheme.Name, name, StringComparison.OrdinalIgnoreCase));

    // Under the lock: the folder of the schemes, scheme or not, whose name is name, ignoring case,
    // other than the folder at except.
    private string? SchemeHolder(string name, string? except) =>
        Directory
            .EnumerateDirectories(SchemesDirectory)
            .FirstOrDefault(path => path != except && string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase));

    // Under the lock: the name active.json holds, or null, logged, when it holds none.
    private async Task<string?> ReadActiveAsync(CancellationToken cancellationToken)
    {
        JsonNode? record;
        try
        {
            record = JsonNode.Parse(await File.ReadAllTextAsync(ActivePath, cancellationToken));
        }
        catch (JsonException ex)
        {
            Logger.Warning("No ambient scheme is active: {Path} holds no JSON: {Detail}", ActivePath, ex.Message);
            return null;
        }

        if (
            record is JsonObject active
            && active[ActiveSchemeName] is JsonValue name
            && name.GetValueKind() == JsonValueKind.String
        )
            return name.GetValue<string>();

        Logger.Warning("No ambient scheme is active: {Path} holds no JSON object of a string scheme", ActivePath);
        return null;
    }

    // Under the lock: names name the active scheme, in active.json and here. The file is written
    // whole, to a temporary file renamed over it, so a write the process does not finish leaves
    // the one before.
    private async Task WriteActiveAsync(string name, CancellationToken cancellationToken)
    {
        var temporary = Path.Combine(_directory, $".active.{Guid.NewGuid():N}.tmp");
        try
        {
            var record = new JsonObject { [ActiveSchemeName] = name };
            await File.WriteAllTextAsync(temporary, record.ToJsonString(), cancellationToken);
            File.Move(temporary, ActivePath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        _active = name;
    }

    // Under the lock: the tracks of scheme. A file probed before is probed again only once it has
    // changed.
    private async Task<List<Track>> TracksAsync(SchemeFolder scheme, CancellationToken cancellationToken)
    {
        var probed = new Dictionary<string, (DateTime Modified, Probed Probed)>();
        var leftOut = new HashSet<string>();
        var tracks = new List<Track>();

        foreach (var named in Files(scheme).GroupBy(file => file.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (named.Count() > 1)
            {
                foreach (var file in named)
                    LeaveOut(file.Path, "Another file in the scheme's track folders has its name, ignoring case and extension.");
                continue;
            }

            var (path, name, state) = named.Single();
            if (BrokenNameRule(name, "track") is { } broken)
            {
                LeaveOut(path, broken);
                continue;
            }

            var modified = File.GetLastWriteTimeUtc(path);
            var found =
                _probed.TryGetValue(path, out var earlier) && earlier.Modified == modified
                    ? earlier.Probed
                    : await probe.ProbeAsync(path, cancellationToken);
            probed[path] = (modified, found);

            switch (found)
            {
                case ProbedAudio audio:
                    tracks.Add(new Track(name, state, audio.Duration, path));
                    break;
                case NotAudio notAudio:
                    LeaveOut(path, NotAudioDetail(notAudio));
                    break;
            }
        }

        Forget(scheme.Path);
        foreach (var (path, found) in probed)
            _probed[path] = found;
        _leftOut.UnionWith(leftOut);

        return tracks.OrderBy(track => track.Name, StringComparer.OrdinalIgnoreCase).ToList();

        void LeaveOut(string path, string why)
        {
            leftOut.Add(path);
            if (!_leftOut.Contains(path))
                Logger.Warning("{Path} is no ambient track. {Why}", path, why);
        }
    }

    // Under the lock: drops what the store keeps of the files under folder.
    private void Forget(string folder)
    {
        foreach (var path in _probed.Keys.Where(path => Within(path, folder)).ToList())
            _probed.Remove(path);
        _leftOut.RemoveWhere(path => Within(path, folder));
    }

    // Under the lock: what the store keeps of the files under the folder from, now under to.
    private void Rekey(string from, string to)
    {
        _probed = _probed.ToDictionary(entry => Moved(entry.Key), entry => entry.Value);
        _leftOut = _leftOut.Select(Moved).ToHashSet();

        string Moved(string path) => Within(path, from) ? to + path[from.Length..] : path;
    }

    private static bool Within(string path, string folder) =>
        path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.Ordinal);

    // Every file of scheme's three folders, named as the track it would be, in the state of its
    // folder. A folder the volume lacks holds none.
    private static IEnumerable<(string Path, string Name, TrackState State)> Files(SchemeFolder scheme) =>
        Enum.GetValues<TrackState>()
            .Where(state => Directory.Exists(FolderOf(scheme, state)))
            .SelectMany(state =>
                Directory
                    .EnumerateFiles(FolderOf(scheme, state))
                    .Select(path => (path, Path.GetFileNameWithoutExtension(path), state))
            );

    private static string FolderOf(SchemeFolder scheme, TrackState state) => Path.Combine(scheme.Path, FolderName(state));

    // Each state's folder. The data volume keeps the Ambient tracks in enabled/.
    private static string FolderName(TrackState state) =>
        state switch
        {
            TrackState.Ambient => "enabled",
            TrackState.Occasional => "occasional",
            TrackState.Disabled => "disabled",
            _ => throw new UnreachableException($"A track has no state {state}."),
        };

    // Under the lock: the file of any of scheme's folders, track or not, whose name is name,
    // ignoring case and extension, other than the file at except.
    private static string? Holder(SchemeFolder scheme, string name, string? except) =>
        Files(scheme)
            .Where(file => file.Path != except && string.Equals(file.Name, name, StringComparison.OrdinalIgnoreCase))
            .Select(file => file.Path)
            .FirstOrDefault();

    private static FileStream Open(Track track) =>
        new(track.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0, useAsync: true);

    // The sentence saying which of a name's rules name breaks, or null when it keeps them all; what
    // says whose name it is, a track's or a scheme's.
    private static string? BrokenNameRule(string name, string what)
    {
        if (name.Length == 0)
            return $"A {what}'s name cannot be empty.";

        if (name.Length > MaxNameLength)
            return $"A {what}'s name is at most {MaxNameLength} characters, and this one has {name.Length}.";

        if (name.AsSpan().IndexOfAny(ForbiddenInNames) is var forbidden and >= 0)
            return $"A {what}'s name cannot hold '{name[forbidden]}'.";

        if (name.Any(char.IsControl))
            return $"A {what}'s name cannot hold control characters.";

        if (char.IsWhiteSpace(name[0]) || name[0] == '.' || char.IsWhiteSpace(name[^1]) || name[^1] == '.')
            return $"A {what}'s name cannot start or end with a space or a dot.";

        return null;
    }

    // Copies content to file, reading at most one buffer past the limit: false when content holds more.
    private async Task<bool> CopyWithinLimitAsync(Stream content, Stream file, CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long copied = 0;
        int read;
        while ((read = await content.ReadAsync(buffer, cancellationToken)) > 0)
        {
            copied += read;
            if (copied > configuration.MaxBytes)
                return false;

            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return true;
    }

    private static string NotAudioDetail(NotAudio notAudio) =>
        $"The file is not audio the server can play: {notAudio.Reason}.";

    private static SchemeResult SchemeNotFound(string name) =>
        SchemeResult.Refused(SchemeRefusal.NotFound, $"There is no scheme named '{name}'.");

    private SchemeResult SchemeTaken(string name, string holder) =>
        SchemeResult.Refused(SchemeRefusal.NameTaken, $"The name '{name}' is taken, by {Relative(holder)}.");

    // A track's name taken within its scheme, by holder, which the sentence names within the scheme.
    private static TrackResult Taken(SchemeFolder scheme, string name, string holder) =>
        TrackResult.Refused(TrackRefusal.NameTaken, $"The name '{name}' is taken, by {Path.GetRelativePath(scheme.Path, holder)}.");

    private string Relative(string path) => Path.GetRelativePath(_directory, path);

    private static string Seconds(TimeSpan duration) =>
        duration.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture);

    // A scheme as the store finds it: its name and its folder.
    private sealed record SchemeFolder(string Name, string Path);
}
