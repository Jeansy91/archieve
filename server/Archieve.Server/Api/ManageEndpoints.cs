using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>A game as the administration lists it.</summary>
/// <param name="Folder">See <see cref="Game.Folder"/>.</param>
/// <param name="State">What is still to do, see <see cref="ManageEndpoints"/>.</param>
/// <param name="Suggestion">Name of the guessed entry, only in state "match". The same for its source and address.</param>
/// <param name="Package">The newest offered package of <paramref name="System"/>, null if it has no name.</param>
/// <param name="System">The system that the start file is about.</param>
/// <param name="StartFile">The default one of a ready game, the guess in state "clear".</param>
/// <param name="StartProblem">Why there is no guess in state "choose": "several", "none" or "unreadable".</param>
public record ManageGame(
    Guid Id, string Title, string? Edition, int? Year, string? Cover, string Folder, string State, string? Suggestion,
    string? SuggestionSource, string? SuggestionAddress, string? Package, string? System, string? StartFile,
    string? StartProblem);

/// <summary>All games for the administration, with the state of the scan.</summary>
/// <param name="Folders">The games folders as the server sees them.</param>
/// <param name="LastScan">Null if there was none since the server started.</param>
/// <param name="Problem">Of the matching.</param>
public record ManageList(
    List<ManageGame> Games, List<string> Folders, DateTime? LastScan, string? Problem, string? CoverProblem);

public record Release(Guid Id, string? System, string? Path);

public record ReleaseRequest(List<Release?>? Games);

public record ReleaseResult(List<Guid> Changed);

/// <summary>
/// What admins still have to do about the games. The state of one is the first that applies: "pending" not looked up
/// yet, "match" a guessed entry to check, "ready" in the library, "hidden", "gog" or "unsupported" without an offered
/// version, "checking" while the start file is looked for, "clear" with a guess, otherwise "choose".
/// </summary>
public static class ManageEndpoints
{
    private const int MaxReleases = 1000;

    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/manage").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("/games", List);
        admin.MapPost("/releases", Add);
        admin.MapPost("/releases/undo", Undo);
    }

    // Only from the database: asking the disk for every game would take long.
    private static async Task<ManageList> List(
        ArchieveDb db, GamesFolder folder, LibraryScanner scanner, GameMatcher matcher, CoverFetcher covers,
        ILogger<LibraryScanner> logger)
    {
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        List<string> folders = [folder.Path];
        try
        {
            folders = [.. folder.All().Select(f => f.Path)];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "A games folder cannot be read.");
        }
        return new ManageList(
            [.. games.OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase).Select(Item)],
            folders, scanner.LastScan, matcher.Problem, covers.Problem);
    }

    private static ManageGame Item(Game g)
    {
        var state = StateOf(g);
        // The offered systems start with windows. A ready game is about one that has a start file.
        var offered = state == "ready"
            ? g.Offered.First(o => g.StartEntries.Any(e => e.System == o.System))
            : g.Offered.FirstOrDefault();
        var suggested = state == "match" ? g.DetailsSource : null;
        return new ManageGame(
            g.Id, g.Title, g.Edition, g.Year, LibraryEndpoints.CoverAddress(g), g.Folder, state,
            suggested is null ? null : g.MatchName ?? suggested,
            suggested,
            suggested is null ? null : g.MatchAddress ?? GameMatcher.AddressOf(suggested),
            offered?.Package is { Length: > 0 } package ? package : null,
            offered?.System,
            state switch
            {
                "ready" => g.StartEntries.First(e => e.System == offered!.System).Path,
                "clear" => g.StartGuess,
                _ => null,
            },
            state == "choose" ? g.StartGuessState : null);
    }

    private static string StateOf(Game g) => g switch
    {
        { MatchState: null } => "pending",
        { IsAssigned: false } => "match",
        { IsReady: true } => "ready",
        // Nobody has looked into the folder yet.
        { PackagesKey: null } => "checking",
        { Offered.Count: 0, HasHidden: true } => "hidden",
        { Offered.Count: 0, IsGog: true } => "gog",
        { Offered.Count: 0 } => "unsupported",
        { StartGuessState: null } => "checking",
        { StartGuessState: "clear" } => "clear",
        _ => "choose",
    };

    // Releasing a game is nothing but saving its start file, so that all of it is in "game.nfo".
    private static Task<IResult> Add(ReleaseRequest? body, ArchieveDb db, GameMedia media, WishList wishes) =>
        ChangeAsync(body, db, media, wishes, (game, entry) =>
        {
            if (game.StartEntries.Any(e => e.System == entry.System))
                return false;
            game.StartEntries = [.. game.StartEntries, entry];
            return true;
        });

    private static Task<IResult> Undo(ReleaseRequest? body, ArchieveDb db, GameMedia media, WishList wishes) =>
        ChangeAsync(body, db, media, wishes, (game, entry) =>
        {
            // What somebody changed since stays.
            if (game.StartEntries.Where(e => e.System == entry.System).ToList() is not [var only] || only != entry)
                return false;
            game.StartEntries = [.. game.StartEntries.Where(e => e.System != entry.System)];
            return true;
        });

    private static async Task<IResult> ChangeAsync(
        ReleaseRequest? body, ArchieveDb db, GameMedia media, WishList wishes, Func<Game, StartEntry, bool> change)
    {
        if (body?.Games is not { Count: > 0 and <= MaxReleases } games)
            return Problems.Invalid("Gib 1 bis 1.000 Spiele an.");
        var entries = new List<(Guid Id, StartEntry Entry)>();
        foreach (var release in games)
        {
            if (release?.System is not { } system || !GamePackages.Systems.Contains(system)
                || !GameFiles.TryStartFile(release.Path, out var path) || path is null)
                return Problems.Invalid("Gib für jedes Spiel ein System und den Pfad der Startdatei relativ zum Spiel an.");
            entries.Add((release.Id, new StartEntry(system, path)));
        }

        var changed = new List<Guid>();
        foreach (var (id, entry) in entries)
        {
            if (await db.Games.SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing) is not { } game)
                continue;
            var isChanged = false;
            await media.UpdateAsync(db, game, () =>
            {
                isChanged = change(game, entry);
                return Task.CompletedTask;
            });
            if (isChanged && !changed.Contains(id))
                changed.Add(id);
        }
        await wishes.CheckAsync(CancellationToken.None);
        return Results.Ok(new ReleaseResult(changed));
    }
}
