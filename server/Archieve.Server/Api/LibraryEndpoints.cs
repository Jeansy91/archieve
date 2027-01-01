using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <param name="Cover">Address of the picture, or null. It changes with the picture, so browsers can keep it.</param>
/// <param name="Picture">Address of the large picture, or null.</param>
public record GameInfo(
    Guid Id, string Title, string? Edition, string? Genre, int? Year, long Size, DateTime AddedAt, string? Cover, string? Picture);

/// <param name="CoversLoading">More covers are on their way, so it is worth asking again.</param>
/// <param name="CoverProblem">For admins only.</param>
public record LibraryInfo(List<GameInfo> Games, bool CoversLoading, string? CoverProblem);

/// <param name="Pictures">Addresses, the first one is the large picture.</param>
/// <param name="Logo">Address of the lettering with a transparent background, or null.</param>
/// <param name="Description">Markdown.</param>
/// <param name="HasOwnDescription">An admin wrote the description.</param>
/// <param name="IsGog">Its files come from GOG.</param>
/// <param name="DetailsPending">Nobody has looked up the details yet.</param>
public record GamePage(
    Guid Id, string Title, string? Edition, long Size, DateTime AddedAt, string? Cover, string? Description,
    bool HasOwnDescription, string? Genre, string? Developer, int? Year, List<string> Pictures, string? Logo,
    bool IsGog, bool DetailsPending, StartFiles StartFiles);

/// <summary>Which file starts the game on each system, relative with "/", or null.</summary>
public record StartFiles(string? Windows, string? Linux, string? Mac);

/// <param name="Path">Empty or null removes it.</param>
public record StartFileChange(string? Path);

/// <param name="Edition">Empty or null removes it.</param>
public record EditionChange(string? Edition);

/// <param name="Description">Markdown. Empty or null brings back the one that was found online.</param>
public record DescriptionChange(string? Description);

/// <summary>The games: everyone signed in may see them, admins may scan the folder and edit games.</summary>
public static class LibraryEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/library", GetLibrary).RequireAuthorization();
        api.MapGet("/games/{id:guid}", GetGame).RequireAuthorization();
        api.MapPost("/games/{id:guid}/details", LoadDetails).RequireAuthorization();
        api.MapGet("/games/{id:guid}/cover", (Guid id, HttpContext http, PictureStore pictures) =>
            SendPicture(http, pictures.Open(id))).RequireAuthorization();
        api.MapGet("/games/{id:guid}/pictures/{number:int}", (Guid id, int number, HttpContext http, PictureStore pictures) =>
            SendPicture(http, pictures.Open(id, $"{number}"))).RequireAuthorization();
        foreach (var name in new[] { PictureStore.Banner, PictureStore.Logo })
            api.MapGet($"/games/{{id:guid}}/{name}", (Guid id, HttpContext http, PictureStore pictures) =>
                SendPicture(http, pictures.Open(id, name))).RequireAuthorization();
        api.MapPut("/games/{id:guid}/edition", ChangeEdition).RequireAuthorization(SessionAuth.AdminPolicy);
        api.MapPut("/games/{id:guid}/description", ChangeDescription).RequireAuthorization(SessionAuth.AdminPolicy);
        api.MapPut("/games/{id:guid}/start-files/{system}", ChangeStartFile).RequireAuthorization(SessionAuth.AdminPolicy);
        api.MapPost("/library/scan", Scan).RequireAuthorization(SessionAuth.AdminPolicy);
    }

    // The UI sorts, because it knows the German order of umlauts and numbers.
    private static async Task<LibraryInfo> GetLibrary(ClaimsPrincipal principal, ArchieveDb db, CoverFetcher fetcher)
    {
        // Read before the games: a cover saved in between is then fetched by the next request.
        var loading = fetcher.IsBusy;
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        return new LibraryInfo(
            [.. games.Select(g => new GameInfo(
                g.Id, g.Title, g.Edition, g.Genre, g.Year, g.Size, g.AddedAt, CoverAddress(g), PictureAddresses(g).FirstOrDefault()))],
            loading,
            principal.IsInRole(SessionAuth.AdminPolicy) ? fetcher.Problem : null);
    }

    private static async Task<IResult> GetGame(Guid id, ArchieveDb db) =>
        await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is { } game
            ? Results.Ok(PageOf(game))
            : Problems.NotFound("Dieses Spiel gibt es nicht mehr.");

    private static async Task<IResult> LoadDetails(Guid id, ArchieveDb db, DetailsFetcher fetcher)
    {
        await fetcher.FetchAsync(id);
        return await GetGame(id, db);
    }

    private static async Task<IResult> ChangeEdition(Guid id, EditionChange body, ArchieveDb db, GameMedia media)
    {
        const int max = 60;
        var edition = body.Edition?.Trim();
        if (edition?.Length > max || edition?.Any(char.IsControl) == true)
            return Problems.Invalid($"Die Edition darf höchstens {max} Zeichen lang sein.");

        var value = string.IsNullOrEmpty(edition) ? null : edition;
        return await ChangeAsync(id, db, media, g => g.Edition = value);
    }

    private static async Task<IResult> ChangeDescription(Guid id, DescriptionChange body, ArchieveDb db, GameMedia media)
    {
        const int max = 20_000;
        var text = body.Description?.ReplaceLineEndings("\n").Trim();
        if (text?.Length > max)
            return Problems.Invalid("Die Beschreibung darf höchstens 20.000 Zeichen lang sein.");

        var value = string.IsNullOrEmpty(text) ? null : text;
        // Saving the found text unchanged does not make it an own one.
        return await ChangeAsync(id, db, media, g => g.OwnDescription = g.Description == value ? null : value);
    }

    private static async Task<IResult> ChangeStartFile(Guid id, string system, StartFileChange body, ArchieveDb db, GameMedia media)
    {
        Action<Game, string?>? set = system switch
        {
            "windows" => (g, value) => g.StartFileWindows = value,
            "linux" => (g, value) => g.StartFileLinux = value,
            "mac" => (g, value) => g.StartFileMac = value,
            _ => null,
        };
        if (set is null)
            return Problems.NotFound("Dieses System gibt es nicht. Möglich sind windows, linux und mac.");
        if (!GameFiles.TryStartFile(body.Path, out var path))
            return Problems.Invalid("Gib den Pfad der Startdatei relativ zum Spiel an, zum Beispiel Bin/Game.exe. "
                + "Nicht erlaubt sind Doppelpunkte, Angaben wie \"..\" und mehr als 1000 Zeichen.");

        return await ChangeAsync(id, db, media, g => set(g, path));
    }

    private static async Task<IResult> ChangeAsync(Guid id, ArchieveDb db, GameMedia media, Action<Game> change)
    {
        if (await db.Games.SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return Problems.NotFound("Dieses Spiel gibt es nicht mehr.");
        // If the folder cannot be written, the database remembers the change and the next scan tries again.
        await media.UpdateAsync(game, () =>
        {
            change(game);
            return Task.CompletedTask;
        });
        await db.SaveChangesAsync();
        return Results.Ok(PageOf(game));
    }

    private static GamePage PageOf(Game g) => new(
        g.Id, g.Title, g.Edition, g.Size, g.AddedAt, CoverAddress(g), g.OwnDescription ?? g.Description,
        g.OwnDescription is not null, g.Genre, g.Developer, g.Year,
        [.. PictureAddresses(g)],
        g.LogoSource is null ? null : $"/api/games/{g.Id}/{PictureStore.Logo}?v={Version(g.LogoSource)}",
        g.IsGog,
        g.DetailsCheckedAt is null,
        new StartFiles(g.StartFileWindows, g.StartFileLinux, g.StartFileMac));

    private static IEnumerable<string> PictureAddresses(Game g) =>
        Enumerable.Range(0, g.PictureCount).Select(n => $"/api/games/{g.Id}/pictures/{n}?v={Version(g.PicturesSource!)}")
            .Prepend(g.BannerSource is null ? null : $"/api/games/{g.Id}/{PictureStore.Banner}?v={Version(g.BannerSource)}")
            .OfType<string>();

    private static string? CoverAddress(Game game) =>
        game.CoverSource is null ? null : $"/api/games/{game.Id}/cover?v={Version(game.CoverSource)}";

    private static string Version(string source) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..12];

    private static IResult SendPicture(HttpContext http, (Stream Content, string Type)? picture)
    {
        if (picture is not { } found)
            return Problems.NotFound("Dieses Bild gibt es nicht.");
        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        return Results.Stream(found.Content, found.Type);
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
            logger.LogWarning(e, "A games folder cannot be read.");
            return Problems.Conflict("Ein Spieleordner ist nicht lesbar. Prüfe, ob er eingebunden ist und Archieve ihn lesen darf.");
        }
    }
}
