using System.Diagnostics;
using System.Text.Json;

namespace IntercomServer;

/// <summary>A scheme as the API answers it: its name, and whether it is the active one.</summary>
internal sealed record SchemeAnswer(string Name, bool Active)
{
    public static SchemeAnswer Of(Scheme scheme) => new(scheme.Name, scheme.Active);
}

/// <summary>A new scheme: its name.</summary>
internal sealed record NewScheme(string? Name);

/// <summary>
/// A change of a scheme: its new name, <c>true</c> to set it active, or both; either left out
/// stays as it is.
/// </summary>
internal sealed record SchemeChange(string? Name, bool? Active);

/// <summary>
/// The schemes of <see cref="TrackStore"/>, under <c>/api/schemes</c>, for the client role
/// <see cref="Roles.User"/>; the tracks of each are <see cref="TrackEndpoints"/>'. A scheme is
/// named in the path by its name, URL-encoded, and answered as a <see cref="SchemeAnswer"/>. What
/// the store refuses answers <c>application/problem+json</c> whose <c>detail</c> is the store's
/// sentence.
/// </summary>
internal static class SchemeEndpoints
{
    /// <summary>The path of the schemes under <c>/api</c>.</summary>
    public const string SchemesPath = "/schemes";

    private const string NewShape = "A new scheme is a JSON object of a name.";

    private const string ChangeShape = "A change of a scheme is a JSON object of name, active or both.";

    private const string Deactivation = "A scheme stops being active only when another scheme is set active.";

    public static void MapSchemeEndpoints(this IEndpointRouteBuilder api)
    {
        var schemes = api.MapGroup(SchemesPath).RequireAuthorization(policy => policy.RequireRole(Roles.User));

        schemes.MapGet("/", ListAsync);
        schemes.MapPost("/", MakeAsync);
        schemes.MapPatch("/{scheme}", UpdateAsync);
        schemes.MapDelete("/{scheme}", DeleteAsync);
    }

    /// <summary>The path of the scheme named <paramref name="scheme"/>, its name URL-encoded.</summary>
    public static string SchemePath(string scheme) => $"/api{SchemesPath}/{Uri.EscapeDataString(scheme)}";

    private static async Task<IResult> ListAsync(TrackStore store, CancellationToken cancellationToken) =>
        Results.Ok((await store.ListSchemesAsync(cancellationToken)).Select(SchemeAnswer.Of).ToList());

    private static async Task<IResult> MakeAsync(HttpRequest request, TrackStore store, CancellationToken cancellationToken)
    {
        if (await ReadAsync<NewScheme>(request, cancellationToken) is not { Name: { } name })
            return BadRequest(NewShape);

        var result = await store.MakeSchemeAsync(name, cancellationToken);
        return result.Scheme is { } scheme
            ? Results.Created(SchemePath(scheme.Name), SchemeAnswer.Of(scheme))
            : Refused(result);
    }

    private static async Task<IResult> UpdateAsync(
        string scheme,
        HttpRequest request,
        TrackStore store,
        CancellationToken cancellationToken
    )
    {
        if (await ReadAsync<SchemeChange>(request, cancellationToken) is not { } change)
            return BadRequest(ChangeShape);

        if (change.Active == false)
            return BadRequest(Deactivation);

        var result = await store.UpdateSchemeAsync(scheme, change.Name, change.Active == true, cancellationToken);
        return result.Scheme is { } changed ? Results.Ok(SchemeAnswer.Of(changed)) : Refused(result);
    }

    private static async Task<IResult> DeleteAsync(string scheme, TrackStore store, CancellationToken cancellationToken)
    {
        var result = await store.DeleteSchemeAsync(scheme, cancellationToken);
        return result.Scheme != null ? Results.NoContent() : Refused(result);
    }

    // The body as a T; null for one that is not JSON, or is JSON's null.
    private static async Task<T?> ReadAsync<T>(HttpRequest request, CancellationToken cancellationToken)
        where T : class
    {
        if (!request.HasJsonContentType())
            return null;

        try
        {
            return await request.ReadFromJsonAsync<T>(cancellationToken);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static IResult Refused(SchemeResult result) =>
        Results.Problem(
            statusCode: result.Refusal switch
            {
                SchemeRefusal.InvalidName => StatusCodes.Status400BadRequest,
                SchemeRefusal.NotFound => StatusCodes.Status404NotFound,
                SchemeRefusal.NameTaken or SchemeRefusal.Active => StatusCodes.Status409Conflict,
                _ => throw new UnreachableException($"The store refused with {result.Refusal}."),
            },
            detail: result.Detail
        );

    private static IResult BadRequest(string detail) =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: detail);
}
