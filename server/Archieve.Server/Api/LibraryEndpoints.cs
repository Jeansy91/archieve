using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>A game as the library grid shows it.</summary>
/// <param name="Cover">Address of the picture, or null. It changes with the picture, so browsers can keep it.</param>
/// <param name="Picture">Address of the large picture, or null.</param>
public record GameInfo(
    Guid Id, string Title, string? Edition, string? Genre, int? Year, long Size, DateTime AddedAt, string? Cover, string? Picture);

/// <summary>The library as it is right now.</summary>
/// <param name="CoversLoading">More covers are on their way, so it is worth asking again.</param>
/// <param name="CoverProblem">For admins only.</param>
public record LibraryInfo(List<GameInfo> Games, bool CoversLoading, string? CoverProblem);

/// <summary>Everything the page of one game shows.</summary>
/// <param name="Pictures">Addresses, the first one is the large picture.</param>
/// <param name="Logo">Address of the lettering with a transparent background, or null.</param>
/// <param name="Description">Markdown in the user's language, or in the other one if that is missing.</param>
/// <param name="HasOwnDescription">An admin wrote this description.</param>
/// <param name="IsGog">Its files come from GOG.</param>
/// <param name="DetailsPending">Nobody has looked up the details yet.</param>
/// <param name="DescriptionLanguage">The language of <paramref name="Description"/>.</param>
/// <param name="DescriptionBy">Who wrote the found texts, or null for the cleaned texts of a store.</param>
/// <param name="IsReady">The library shows it, see <see cref="Game.IsReady"/>.</param>
/// <param name="Folder">See <see cref="Game.Folder"/>, for admins only.</param>
public record GamePage(
    Guid Id, string Title, string? Edition, long Size, DateTime AddedAt, string? Cover, string? Description,
    bool HasOwnDescription, string? Genre, string? Developer, int? Year, List<string> Pictures, string? Logo,
    bool IsGog, bool DetailsPending, StartFiles StartFiles, List<StartEntry> StartEntries, string DescriptionLanguage,
    string? DescriptionBy, string? DescriptionSources, Descriptions Descriptions, MatchInfo Match, bool IsReady,
    string? Folder);

/// <summary>Which entry online the game is, see <see cref="Game.DetailsSource"/> and <see cref="Game.MatchState"/>.</summary>
/// <param name="Texts">All entries of the texts, the leading one first.</param>
/// <param name="Pictures">The entries chosen for the pictures, empty if they follow the texts.</param>
public record MatchInfo(
    string? Source, string? State, string? Address, string? Name, List<LinkInfo> Texts, List<LinkInfo> Pictures);

public record LinkInfo(string Source, string? Address, string? Name);

public record Descriptions(DescriptionText De, DescriptionText En);

public record DescriptionText(string? Text, bool IsOwn);

/// <summary>The default start file of each system, relative with "/", or null.</summary>
public record StartFiles(string? Windows, string? Linux, string? Mac);

public record StartEntryChange(string? Path, string? Name = null, string? Arguments = null);

/// <summary>The new start entries of one system.</summary>
/// <param name="Entries">All entries of one system, the default first. Empty removes them.</param>
public record StartEntriesChange(List<StartEntryChange?>? Entries);

/// <summary>A new edition for a game.</summary>
/// <param name="Edition">Empty or null removes it.</param>
public record EditionChange(string? Edition);

/// <summary>A description written by an admin, in one language.</summary>
/// <param name="Description">Markdown. Empty or null brings back the one that was found online.</param>
/// <param name="Language">"de" or "en". Null means "de".</param>
public record DescriptionChange(string? Description, string? Language = null);

/// <summary>
/// The games: everyone signed in may see them, admins may scan the folder and edit games. The library lists the ready
/// ones only, but every game has a page, because a client may have it installed.
/// </summary>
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
        api.MapPut("/games/{id:guid}/start-files/{system}", ChangeStartFiles).RequireAuthorization(SessionAuth.AdminPolicy);
        api.MapGet("/games/{id:guid}/start-files/{system}/candidates", GetStartCandidates)
            .RequireAuthorization(SessionAuth.AdminPolicy);
        api.MapPost("/library/scan", Scan).RequireAuthorization(SessionAuth.AdminPolicy);
    }

    // The UI sorts, because it knows the German order of umlauts and numbers.
    private static async Task<LibraryInfo> GetLibrary(ClaimsPrincipal principal, ArchieveDb db, CoverFetcher fetcher)
    {
        // Read before the games: a cover saved in between is then fetched by the next request.
        var loading = fetcher.IsBusy;
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        return new LibraryInfo(
            [.. games.Where(g => g.IsReady).Select(g => new GameInfo(
                g.Id, g.Title, g.Edition, g.Genre, g.Year, g.Size, g.AddedAt, CoverAddress(g), PictureAddresses(g).FirstOrDefault()))],
            loading,
            principal.IsInRole(SessionAuth.AdminPolicy) ? fetcher.Problem : null);
    }

    private static async Task<IResult> GetGame(Guid id, ClaimsPrincipal principal, ArchieveDb db) =>
        await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is { } game
            ? Results.Ok(PageOf(game, await LanguageAsync(principal, db), principal.IsInRole(SessionAuth.AdminPolicy)))
            : Problems.NotFound("Dieses Spiel gibt es nicht mehr.");

    private static async Task<string> LanguageAsync(ClaimsPrincipal principal, ArchieveDb db)
    {
        var id = SessionAuth.UserId(principal);
        return await db.Users.Where(u => u.Id == id).Select(u => u.DescriptionLanguage).SingleAsync();
    }

    private static async Task<IResult> LoadDetails(Guid id, ClaimsPrincipal principal, ArchieveDb db, DetailsFetcher fetcher)
    {
        await fetcher.FetchAsync(id);
        return await GetGame(id, principal, db);
    }

    private static async Task<IResult> ChangeEdition(
        Guid id, EditionChange body, ClaimsPrincipal principal, ArchieveDb db, GameMedia media)
    {
        const int max = 60;
        var edition = body.Edition?.Trim();
        if (edition?.Length > max || edition?.Any(char.IsControl) == true)
            return Problems.Invalid($"Die Edition darf höchstens {max} Zeichen lang sein.");

        var value = string.IsNullOrEmpty(edition) ? null : edition;
        return await ChangeAsync(id, principal, db, media, g => g.Edition = value);
    }

    private static async Task<IResult> ChangeDescription(
        Guid id, DescriptionChange body, ClaimsPrincipal principal, ArchieveDb db, GameMedia media)
    {
        const int max = 20_000;
        var text = body.Description?.ReplaceLineEndings("\n").Trim();
        if (text?.Length > max)
            return Problems.Invalid("Die Beschreibung darf höchstens 20.000 Zeichen lang sein.");

        var language = body.Language ?? "de";
        if (!AccountEndpoints.Languages.Contains(language))
            return Problems.Invalid("Als Sprache der Beschreibung gibt es Deutsch (de) und Englisch (en).");

        var value = string.IsNullOrEmpty(text) ? null : text;
        return await ChangeAsync(id, principal, db, media, g =>
        {
            var (found, own, other) = language == "de"
                ? (g.Description, g.OwnDescription, g.OwnDescriptionEn ?? g.DescriptionEn)
                : (g.DescriptionEn, g.OwnDescriptionEn, g.OwnDescription ?? g.Description);
            // Saving the shown text unchanged does not make it an own one, also if it is shown for a missing language.
            var result = value == found || found is null && own is null && value == other ? null : value;
            if (language == "de")
                g.OwnDescription = result;
            else
                g.OwnDescriptionEn = result;
        });
    }

    private static async Task<IResult> ChangeStartFiles(
        Guid id, string system, StartEntriesChange? body, ClaimsPrincipal principal, ArchieveDb db, GameMedia media,
        WishList wishes)
    {
        const int max = 50;
        if (!GamePackages.Systems.Contains(system))
            return UnknownSystem();
        if (body?.Entries is not { } changes || changes.Any(c => c is null))
            return Problems.Invalid("Diese Liste der Startdateien ist ungültig.");
        if (changes.Count > max)
            return Problems.Invalid($"Du kannst höchstens {max} Startdateien pro System angeben.");

        var entries = new List<StartEntry>();
        foreach (var change in changes)
        {
            if (!GameFiles.TryStartFile(change!.Path, out var path) || path is null)
                return Problems.Invalid("Gib den Pfad der Startdatei relativ zum Spiel an, zum Beispiel Bin/Game.exe. "
                    + "Nicht erlaubt sind Doppelpunkte, Angaben wie \"..\" und mehr als 1000 Zeichen.");
            var name = change.Name?.Trim();
            if (name?.Length > StartEntry.MaxName || name?.Any(char.IsControl) == true)
                return Problems.Invalid($"Der Name darf höchstens {StartEntry.MaxName} Zeichen lang sein und keine Steuerzeichen enthalten.");
            var arguments = change.Arguments?.Trim();
            if (arguments?.Length > StartEntry.MaxArguments || arguments?.Any(char.IsControl) == true)
                return Problems.Invalid("Die Startparameter dürfen höchstens 1.000 Zeichen lang sein und keine Steuerzeichen enthalten.");
            entries.Add(new StartEntry(
                system, path, string.IsNullOrEmpty(name) ? null : name, string.IsNullOrEmpty(arguments) ? null : arguments));
        }

        var result = await ChangeAsync(id, principal, db, media,
            g => g.StartEntries = [.. g.StartEntries.Where(e => e.System != system), .. entries]);
        // The game may be ready now.
        await wishes.CheckAsync(CancellationToken.None);
        return result;
    }

    private static async Task<IResult> GetStartCandidates(Guid id, string system, ArchieveDb db, StartCandidates candidates)
    {
        if (!GamePackages.Systems.Contains(system))
            return UnknownSystem();
        if (await db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return Problems.NotFound("Dieses Spiel gibt es nicht mehr.");
        try
        {
            return Results.Ok(candidates.Find(game, system));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return DownloadEndpoints.Unreadable();
        }
    }

    private static IResult UnknownSystem() =>
        Problems.NotFound("Dieses System gibt es nicht. Möglich sind windows, linux und mac.");

    private static async Task<IResult> ChangeAsync(
        Guid id, ClaimsPrincipal principal, ArchieveDb db, GameMedia media, Action<Game> change)
    {
        if (await db.Games.SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
            return Problems.NotFound("Dieses Spiel gibt es nicht mehr.");
        // If the folder cannot be written, the database remembers the change and the next scan tries again.
        await media.UpdateAsync(db, game, () =>
        {
            change(game);
            return Task.CompletedTask;
        });
        return Results.Ok(PageOf(game, await LanguageAsync(principal, db), principal.IsInRole(SessionAuth.AdminPolicy)));
    }

    internal static Task<IResult> PageAsync(Guid id, ClaimsPrincipal principal, ArchieveDb db) => GetGame(id, principal, db);

    private static GamePage PageOf(Game g, string language, bool isAdmin)
    {
        var descriptions = new Descriptions(
            new DescriptionText(g.OwnDescription ?? g.Description, g.OwnDescription is not null),
            new DescriptionText(g.OwnDescriptionEn ?? g.DescriptionEn, g.OwnDescriptionEn is not null));
        var (wanted, other, otherLanguage) = language == "en"
            ? (descriptions.En, descriptions.De, "de")
            : (descriptions.De, descriptions.En, "en");
        var (shown, shownLanguage) = wanted.Text is null && other.Text is not null ? (other, otherLanguage) : (wanted, language);
        return new GamePage(
            g.Id, g.Title, g.Edition, g.Size, g.AddedAt, CoverAddress(g), shown.Text,
            shown.IsOwn, g.Genre, g.Developer, g.Year,
            [.. PictureAddresses(g)],
            AddressesOf(g, PictureStore.Logo).FirstOrDefault(),
            g.IsGog,
            g.DetailsCheckedAt is null,
            new StartFiles(DefaultStart(g, "windows"), DefaultStart(g, "linux"), DefaultStart(g, "mac")),
            [.. g.StartEntries.OrderBy(e => Array.IndexOf(GamePackages.Systems, e.System))],
            shownLanguage, g.DescriptionBy, g.DescriptionSources, descriptions,
            new MatchInfo(g.DetailsSource, g.MatchState, g.MatchAddress ?? GameMatcher.AddressOf(g.DetailsSource), g.MatchName,
                LinkInfos(g.TextLinks()), LinkInfos(g.PictureEntries)),
            g.IsReady,
            isAdmin ? g.Folder : null);
    }

    private static List<LinkInfo> LinkInfos(List<GameLink> links) =>
        [.. links.Select(l => new LinkInfo(l.Source, l.Address ?? GameMatcher.AddressOf(l.Source), l.Name))];

    private static string? DefaultStart(Game g, string system) => g.StartEntries.FirstOrDefault(e => e.System == system)?.Path;

    internal static IEnumerable<string> PictureAddresses(Game g) =>
        AddressesOf(g, PictureStore.Banner).Concat(AddressesOf(g, GameMedia.ScreenshotKind));

    internal static string? CoverAddress(Game game) => AddressesOf(game, GameMedia.CoverKind).FirstOrDefault();

    /// <summary>The pictures a game has of a kind, see <see cref="GameMedia.Kinds"/>.</summary>
    internal static List<string> AddressesOf(Game g, string kind)
    {
        var (path, source) = kind switch
        {
            GameMedia.CoverKind => ("cover", g.CoverSource),
            PictureStore.Banner => (kind, g.BannerSource),
            PictureStore.Logo => (kind, g.LogoSource),
            _ => ("pictures", g.PicturesSource),
        };
        if (source is null)
            return [];
        var address = $"/api/games/{g.Id}/{path}";
        var version = $"?v={Version(source)}";
        return kind == GameMedia.ScreenshotKind
            ? [.. Enumerable.Range(0, g.PictureCount).Select(n => $"{address}/{n}{version}")]
            : [address + version];
    }

    private static string Version(string source) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(source)))[..12];

    internal static IResult SendPicture(HttpContext http, (Stream Content, string Type)? picture)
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
