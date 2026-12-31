using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

public record GameInfo(Guid Id, string Title, long Size, DateTime AddedAt);

/// <summary>The games: everyone signed in may see them, admins may scan the folder.</summary>
public static class LibraryEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/games", ListGames).RequireAuthorization();
        api.MapPost("/library/scan", Scan).RequireAuthorization(SessionAuth.AdminPolicy);
    }

    // The UI sorts, because it knows the German order of umlauts and numbers.
    private static async Task<List<GameInfo>> ListGames(ArchieveDb db) =>
        await db.Games.Where(g => !g.IsMissing)
            .Select(g => new GameInfo(g.Id, g.Title, g.Size, g.AddedAt)).ToListAsync();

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
