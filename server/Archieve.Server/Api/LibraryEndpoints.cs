using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <param name="Cover">Address of the picture, or null. It changes with the picture, so browsers can keep it.</param>
public record GameInfo(Guid Id, string Title, long Size, DateTime AddedAt, string? Cover);

/// <param name="CoversLoading">More covers are on their way, so it is worth asking again.</param>
/// <param name="CoverProblem">For admins only.</param>
public record LibraryInfo(List<GameInfo> Games, bool CoversLoading, string? CoverProblem);

/// <summary>The games: everyone signed in may see them, admins may scan the folder.</summary>
public static class LibraryEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/library", GetLibrary).RequireAuthorization();
        api.MapGet("/games/{id:guid}/cover", GetCover).RequireAuthorization();
        api.MapPost("/library/scan", Scan).RequireAuthorization(SessionAuth.AdminPolicy);
    }

    // The UI sorts, because it knows the German order of umlauts and numbers.
    private static async Task<LibraryInfo> GetLibrary(ClaimsPrincipal principal, ArchieveDb db, CoverFetcher fetcher)
    {
        // Read before the games: a cover saved in between is then fetched by the next request.
        var loading = fetcher.IsBusy;
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        return new LibraryInfo(
            [.. games.Select(g => new GameInfo(g.Id, g.Title, g.Size, g.AddedAt, CoverAddress(g)))],
            loading,
            principal.IsInRole(SessionAuth.AdminPolicy) ? fetcher.Problem : null);
    }

    private static string? CoverAddress(Game game) => game.CoverSource is null
        ? null
        : $"/api/games/{game.Id}/cover?v={Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(game.CoverSource)))[..12]}";

    private static IResult GetCover(Guid id, HttpContext http, CoverStore covers)
    {
        if (covers.Open(id) is not { } cover)
            return Problems.NotFound("Zu diesem Spiel gibt es kein Cover.");
        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.Stream(cover.Content, cover.Type);
    }

    private static async Task<IResult> Scan(LibraryScanner scanner, ILogger<LibraryScanner> logger)
    {
        try
        {
            return await scanner.ScanAsync() is { } result
                ? Results.Ok(result)
                : Problems.Conflict("Der Spieleordner wird gerade schon eingelesen.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "The games folder cannot be read.");
            return Problems.Conflict("Der Spieleordner ist nicht lesbar. Prüfe, ob er eingebunden ist und Archieve ihn lesen darf.");
        }
    }
}
