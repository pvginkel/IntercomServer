using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace IntercomServer;

/// <summary>
/// A track as the API answers it, its <paramref name="State"/> by its code
/// (<see cref="TrackEndpoints.StateCodes"/>) and its <paramref name="Duration"/> in seconds.
/// </summary>
internal sealed record TrackAnswer(string Name, string State, double Duration)
{
    public static TrackAnswer Of(Track track) =>
        new(track.Name, TrackEndpoints.StateCodes[track.State], track.Duration.TotalSeconds);
}

/// <summary>
/// A change of a track: its new name, its new state by its code, or both; either left out stays
/// as it is.
/// </summary>
internal sealed record TrackChange(string? Name, string? State);

/// <summary>
/// The ambient tracks of each of <see cref="TrackStore"/>'s schemes, under
/// <c>/api/schemes/{scheme}/tracks</c>, for the client role <see cref="Roles.User"/>, each route
/// acting within the scheme its path names. A scheme and a track are named in the path by their
/// names, URL-encoded, and a track is answered as a <see cref="TrackAnswer"/>. What the store
/// refuses answers <c>application/problem+json</c> whose <c>detail</c> is the store's sentence.
/// </summary>
internal static class TrackEndpoints
{
    private const string UploadShape = "An upload is a multipart form of name, then file.";

    private const string ChangeShape = "A change is a JSON object of name, state or both.";

    private const string StateShape = "A track's state is ambient, occasional or disabled.";

    /// <summary>The code a track's <c>state</c> names each <see cref="TrackState"/> by.</summary>
    public static readonly IReadOnlyDictionary<TrackState, string> StateCodes = new Dictionary<TrackState, string>
    {
        [TrackState.Ambient] = "ambient",
        [TrackState.Occasional] = "occasional",
        [TrackState.Disabled] = "disabled",
    };

    private static readonly Dictionary<string, TrackState> States = StateCodes.ToDictionary(
        code => code.Value,
        code => code.Key,
        StringComparer.Ordinal
    );

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static void MapTrackEndpoints(this IEndpointRouteBuilder api)
    {
        var tracks = api.MapGroup($"{SchemeEndpoints.SchemesPath}/{{scheme}}/tracks")
            .RequireAuthorization(policy => policy.RequireRole(Roles.User));

        tracks.MapGet("/", ListAsync);
        // No request limit: the route reads a bounded part of an upload, its file no further than
        // the store's limit, and Kestrel reads on through the rest of a refused one, so the client
        // gets its 413. Past a request limit, Kestrel closes the connection instead.
        tracks.MapPost("/", UploadAsync).WithMetadata(new DisableRequestSizeLimitAttribute());
        tracks.MapPatch("/{name}", UpdateAsync);
        tracks.MapDelete("/{name}", DeleteAsync);
        tracks.MapGet("/{name}/audio", AudioAsync);
    }

    private static async Task<IResult> ListAsync(string scheme, TrackStore tracks, CancellationToken cancellationToken) =>
        await tracks.ListAsync(scheme, cancellationToken) is { } list
            ? Results.Ok(list.Select(TrackAnswer.Of).ToList())
            : Refused(TrackStore.NoScheme(scheme));

    // The form is read as it arrives, so the file streams into the store, which stops reading it
    // once it holds more than the limit.
    private static async Task<IResult> UploadAsync(
        string scheme,
        HttpRequest request,
        TrackStore tracks,
        CancellationToken cancellationToken
    )
    {
        if (Boundary(request) is not { } boundary)
            return BadRequest(UploadShape);

        // Before the form is read, so an upload into no scheme is refused with its file neither
        // staged nor probed; the store looks again as the upload lands.
        if (await tracks.FindSchemeAsync(scheme, cancellationToken) is not { } found)
            return Refused(TrackStore.NoScheme(scheme));

        var form = new MultipartReader(boundary, request.Body);

        if (await form.ReadNextSectionAsync(cancellationToken) is not { } nameSection || FieldName(nameSection) != "name")
            return BadRequest(UploadShape);

        if (await ReadNameAsync(nameSection.Body, cancellationToken) is not { } name)
            return BadRequest(
                $"A track's name is at most {TrackStore.MaxNameLength} characters, and this one has more."
            );

        if (await form.ReadNextSectionAsync(cancellationToken) is not { } fileSection || FieldName(fileSection) != "file")
            return BadRequest(UploadShape);

        var result = await tracks.UploadAsync(scheme, name, fileSection.Body, cancellationToken);
        return result.Track is { } track
            ? Results.Created(
                $"{SchemeEndpoints.SchemePath(found.Name)}/tracks/{Uri.EscapeDataString(track.Name)}",
                TrackAnswer.Of(track)
            )
            : Refused(result);
    }

    private static async Task<IResult> UpdateAsync(
        string scheme,
        string name,
        HttpRequest request,
        TrackStore tracks,
        CancellationToken cancellationToken
    )
    {
        if (!request.HasJsonContentType())
            return BadRequest(ChangeShape);

        TrackChange? change;
        try
        {
            change = await request.ReadFromJsonAsync<TrackChange>(cancellationToken);
        }
        catch (JsonException)
        {
            return BadRequest(ChangeShape);
        }

        if (change == null)
            return BadRequest(ChangeShape);

        TrackState? state = null;
        if (change.State != null)
        {
            if (!States.TryGetValue(change.State, out var known))
                return BadRequest(StateShape);
            state = known;
        }

        var result = await tracks.UpdateAsync(scheme, name, change.Name, state, cancellationToken);
        return result.Track is { } track ? Results.Ok(TrackAnswer.Of(track)) : Refused(result);
    }

    private static async Task<IResult> DeleteAsync(
        string scheme,
        string name,
        TrackStore tracks,
        CancellationToken cancellationToken
    )
    {
        var result = await tracks.DeleteAsync(scheme, name, cancellationToken);
        return result.Track != null ? Results.NoContent() : Refused(result);
    }

    private static async Task<IResult> AudioAsync(
        string scheme,
        string name,
        TrackStore tracks,
        CancellationToken cancellationToken
    )
    {
        if (await tracks.OpenAsync(scheme, name, cancellationToken) is not { } opened)
            return Refused(
                await tracks.FindSchemeAsync(scheme, cancellationToken) == null
                    ? TrackStore.NoScheme(scheme)
                    : TrackStore.NotFound(name)
            );

        return Results.File(
            opened.Audio,
            ContentTypes.TryGetContentType(opened.Track.Path, out var contentType)
                ? contentType
                : "application/octet-stream",
            enableRangeProcessing: true
        );
    }

    // The boundary of a multipart/form-data body; null for any other body.
    private static string? Boundary(HttpRequest request) =>
        MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
        && type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
        && HeaderUtilities.RemoveQuotes(type.Boundary) is { Length: > 0 } boundary
            ? boundary.Value
            : null;

    private static string? FieldName(MultipartSection section) =>
        section.GetContentDispositionHeader() is { } disposition
        && disposition.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)
            ? HeaderUtilities.RemoveQuotes(disposition.Name).Value
            : null;

    // Null for a name longer than the rules allow, read no further than one character past it.
    private static async Task<string?> ReadNameAsync(Stream body, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(body, Encoding.UTF8, leaveOpen: true);
        var name = new char[TrackStore.MaxNameLength + 1];
        var read = await reader.ReadBlockAsync(name, cancellationToken);
        return read > TrackStore.MaxNameLength ? null : new string(name, 0, read);
    }

    private static IResult Refused(TrackResult result) =>
        Results.Problem(
            statusCode: result.Refusal switch
            {
                TrackRefusal.InvalidName or TrackRefusal.NotAudio => StatusCodes.Status400BadRequest,
                TrackRefusal.NotFound => StatusCodes.Status404NotFound,
                TrackRefusal.NameTaken => StatusCodes.Status409Conflict,
                TrackRefusal.TooLong or TrackRefusal.TooLarge => StatusCodes.Status413PayloadTooLarge,
                _ => throw new UnreachableException($"The store refused with {result.Refusal}."),
            },
            detail: result.Detail
        );

    private static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: detail);
}
