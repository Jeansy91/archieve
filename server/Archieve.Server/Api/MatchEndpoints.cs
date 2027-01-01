using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <param name="Open">The games that are "unsure".</param>
/// <param name="Pending">Games nobody has looked up yet.</param>
public record MatchList(List<MatchItem> Open, int Pending, string? Problem);

/// <param name="Suggestion">Name of the guessed entry, null if nothing was found.</param>
public record MatchItem(Guid Id, string Title, string? Edition, int? Year, string? Cover, string? Source, string? Suggestion);

/// <param name="UnknownPictures">Pictures in the folder of which nobody knows whether the user put them there.</param>
public record MatchDetails(
    string? Source, string? State, CandidateInfo? Current, List<CandidateInfo> Candidates, string SearchTerm,
    int UnknownPictures, string? Problem);

public record CandidateSearch(List<CandidateInfo> Candidates, string? Problem);

/// <param name="Picture">Address on this server, because the page loads no pictures from elsewhere.</param>
/// <param name="Fits">Title and year prove that it is this game.</param>
public record CandidateInfo(string Source, string Shop, string Title, int? Year, string? Picture, string Address, bool Fits);

/// <param name="Mode">"entry", "none" or "auto".</param>
public record MatchChange(string? Source, string? Mode, bool ReplacePictures = false);

/// <summary>Which game online a game is, for admins only.</summary>
public static class MatchEndpoints
{
    private const int MaxQuery = 200;
    private const int CachedPictures = 60;

    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("/matches", List);
        admin.MapGet("/games/{id:guid}/match", Get);
        admin.MapGet("/games/{id:guid}/match/search", Search);
        admin.MapPut("/games/{id:guid}/match", Put);
        admin.MapGet("/match/picture/{source}", Picture);
    }

    private static async Task<MatchList> List(ArchieveDb db, GameMatcher matcher)
    {
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        return new MatchList(
            [.. games.Where(g => g.MatchState == "unsure").OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                .Select(g => new MatchItem(g.Id, g.Title, g.Edition, g.Year, LibraryEndpoints.CoverAddress(g), g.DetailsSource,
                    g.DetailsSource is null ? null : g.MatchName ?? g.DetailsSource))],
            games.Count(g => g.MatchState is null),
            matcher.Problem);
    }

    private static async Task<IResult> Get(Guid id, ArchieveDb db, GameMatcher matcher, GameMedia media, CancellationToken ct)
    {
        if (await FindAsync(id, db, ct) is not { } game)
            return NoGame();
        var result = await matcher.DecideAsync(game, ct);
        var candidates = result.Candidates;
        var failed = result.Failed;
        var current = candidates.Find(c => c.Source == game.DetailsSource);
        if (current is null && game.DetailsSource is { } source)
        {
            (current, var missing) = await matcher.ByIdAsync(game, source, ct);
            failed = [.. failed.Union(missing)];
            if (current is not null)
                candidates = [.. candidates.Take(11).Append(current).OrderBy(c => !c.Fits)];
        }
        // The choice is the best one, wherever the order of the shops put it.
        if (result.Choice is { } best && candidates.Remove(best))
            candidates.Insert(0, best);
        var infos = candidates.Select(c => Info(c, matcher)).ToList();
        return Results.Ok(new MatchDetails(
            game.DetailsSource, game.MatchState, infos.Find(c => c.Source == game.DetailsSource), infos,
            TitleMatch.SearchTerm(game.Title), media.UnknownPictures(game), ProblemOf(failed)));
    }

    private static async Task<IResult> Search(
        Guid id, string? query, ArchieveDb db, GameMatcher matcher, CancellationToken ct)
    {
        var term = query?.Trim() ?? "";
        if (term.Length is 0 or > MaxQuery || term.Any(char.IsControl))
            return Problems.Invalid($"Gib einen Titel oder die Adresse eines Eintrags an, höchstens {MaxQuery} Zeichen.");
        if (await FindAsync(id, db, ct) is not { } game)
            return NoGame();
        var result = await matcher.FindAsync(game, term, ct);
        return Results.Ok(new CandidateSearch([.. result.Candidates.Select(c => Info(c, matcher))], ProblemOf(result.Failed)));
    }

    private static async Task<IResult> Put(
        Guid id, MatchChange body, ClaimsPrincipal principal, ArchieveDb db, DetailsFetcher fetcher)
    {
        if (body.Mode is not ("entry" or "none" or "auto"))
            return Problems.Invalid("Möglich sind die Arten entry, none und auto.");
        if (body.Mode == "entry" && (body.Source is null || !GameMatcher.IsSource(body.Source)))
            return Problems.Invalid("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche.");
        return await fetcher.ChooseAsync(id, body.Mode, body.Mode == "entry" ? body.Source : null, body.ReplacePictures) switch
        {
            Choosing.NoGame => NoGame(),
            Choosing.NoEntry => Problems.Invalid("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche."),
            _ => await LibraryEndpoints.PageAsync(id, principal, db),
        };
    }

    // Loads only from the picture hosts of the shops, never from an address the caller names.
    private static async Task<IResult> Picture(
        string source, HttpContext http, GameMatcher matcher, SteamStore steam, GogCatalog gog, CancellationToken ct)
    {
        var missing = Problems.NotFound("Dieses Bild gibt es nicht.");
        if (!GameMatcher.IsSource(source))
            return missing;
        if (!matcher.ShownPictures.TryGetValue(source, out var picture))
        {
            var entry = new Entry("", source, null);
            var listed = matcher.PictureOf(source);
            try
            {
                if (entry.SteamId is { } app)
                    picture = await steam.PictureAsync(SteamStore.CoverAddress(app), ct)
                        ?? (listed is null ? null : await steam.PictureAsync(listed, ct));
                else if (entry.GogId is not null && listed is not null)
                    picture = await gog.PictureAsync(listed, ct);
            }
            catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
            {
                return missing;
            }
            if (picture is null || PictureStore.TypeOf(picture) is null)
                return missing;
            if (matcher.ShownPictures.Count >= CachedPictures)
                matcher.ShownPictures.Clear();
            matcher.ShownPictures[source] = picture;
        }
        http.Response.Headers.CacheControl = "private, max-age=86400";
        return Results.Bytes(picture, PictureStore.TypeOf(picture));
    }

    private static Task<Game?> FindAsync(Guid id, ArchieveDb db, CancellationToken ct) =>
        db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing, ct);

    private static IResult NoGame() => Problems.NotFound("Dieses Spiel gibt es nicht mehr.");

    private static string? ProblemOf(List<string> failed) => failed.Count == 0
        ? null
        : $"Keine richtige Antwort von {string.Join(" und ", failed)}. Die Liste ist vielleicht nicht vollständig.";

    private static CandidateInfo Info(Candidate c, GameMatcher matcher) => new(
        c.Source, c.Shop, c.Title, c.Year,
        c.Source.StartsWith("steam:", StringComparison.Ordinal) || matcher.PictureOf(c.Source) is not null
            ? $"/api/match/picture/{c.Source}"
            : null,
        c.Address, c.Fits);
}
