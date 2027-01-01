using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>What is open about the matching of the library.</summary>
/// <param name="Open">The games that are "unsure".</param>
/// <param name="Pending">Games nobody has looked up yet.</param>
public record MatchList(List<MatchItem> Open, int Pending, string? Problem);

/// <summary>A game whose entry an admin should check.</summary>
/// <param name="Suggestion">Name of the guessed entry, null if nothing was found.</param>
/// <param name="Folder">See <see cref="Game.Folder"/>: with the name of the games folder in front, unless it is the main one.</param>
public record MatchItem(
    Guid Id, string Title, string Folder, string? Edition, int? Year, string? Cover, string? Source, string? Suggestion);

/// <summary>What an admin can choose for a game, and what it has now.</summary>
/// <param name="UnknownPictures">Pictures in the folder of which nobody knows whether the user put them there.</param>
/// <param name="Texts">All entries of the texts, the leading one first.</param>
/// <param name="Pictures">The entries chosen for the pictures, empty if they follow the texts.</param>
/// <param name="OwnText">An admin wrote a description, which is shown instead of a found one.</param>
/// <param name="PictureKinds">Always all kinds: cover, banner, logo, screenshots.</param>
public record MatchDetails(
    string Folder, string? Source, string? State, CandidateInfo? Current, List<CandidateInfo> Candidates, string SearchTerm,
    int UnknownPictures, string? Problem, List<CandidateInfo> Texts, List<CandidateInfo> Pictures,
    bool OwnText, List<PictureKind> PictureKinds);

/// <summary>What a game has of a kind of picture.</summary>
/// <param name="State">"free", "unknown" or "own", see <see cref="PictureState"/>.</param>
/// <param name="Picked">The ids chosen by hand in their order, empty if Archieve chooses.</param>
/// <param name="Current">The addresses of what the game has now.</param>
public record PictureKind(string Kind, string State, List<string> Picked, List<string> Current);

public record CandidateSearch(List<CandidateInfo> Candidates, string? Problem);

/// <summary>An entry online as the page shows it.</summary>
/// <param name="Picture">Address on this server, because the page loads no pictures from elsewhere.</param>
/// <param name="Fits">Title and year prove that it is this game.</param>
public record CandidateInfo(string Source, string Shop, string Title, int? Year, string? Picture, string Address, bool Fits);

/// <summary>What an admin chose for a game.</summary>
/// <param name="Source">The entry of mode "entry", for texts and pictures.</param>
/// <param name="Mode">"entry", "entries", "pictures" (the entries stay), "none" or "auto".</param>
/// <param name="Texts">The entries of mode "entries" for the texts, the leading one first.</param>
/// <param name="Pictures">Those for the pictures, best first. None: they follow the texts.</param>
/// <param name="Picks">Pictures chosen one by one, for modes "entries" and "pictures".</param>
/// <param name="Replace">Kinds whose files of unknown origin a pick may replace.</param>
public record MatchChange(
    string? Source, string? Mode, bool ReplacePictures = false, List<string>? Texts = null, List<string>? Pictures = null,
    PicturePicks? Picks = null, List<string>? Replace = null);

/// <summary>What an entry would bring, for a look before choosing it.</summary>
/// <param name="De">Markdown, null if the entry has no German text.</param>
public record EntryPreview(string? De, string? En, List<PreviewPicture> Pictures, string? Problem);

/// <summary>A picture that an entry offers.</summary>
/// <param name="Id">The same for the same picture, whichever entry shows it.</param>
/// <param name="Shop">"Steam", "GOG" or "SteamGridDB".</param>
/// <param name="Title">What the entry is called.</param>
/// <param name="Preview">Address on this server, because the page loads no pictures from elsewhere.</param>
public record PreviewPicture(string Id, string Kind, string Shop, string Title, string Preview);

/// <summary>Which game online a game is, for admins only. The pictures of entries are for everyone signed in.</summary>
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
        admin.MapGet("/games/{id:guid}/match/preview/{source}", Preview);
        // The search of the wish list shows them too.
        api.MapGet("/match/picture/{source}", Picture).RequireAuthorization();
    }

    private static async Task<MatchList> List(ArchieveDb db, GameMatcher matcher)
    {
        var games = await db.Games.AsNoTracking().Where(g => !g.IsMissing).ToListAsync();
        return new MatchList(
            [.. games.Where(g => g.MatchState == "unsure").OrderBy(g => g.Title, StringComparer.OrdinalIgnoreCase)
                .Select(g => new MatchItem(g.Id, g.Title, g.Folder, g.Edition, g.Year, LibraryEndpoints.CoverAddress(g), g.DetailsSource,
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
        var offered = GameMatcher.WithWikipedia(game, candidates);
        var assigned = new Dictionary<string, CandidateInfo>();
        foreach (var link in game.TextLinks().Concat(game.PictureEntries).DistinctBy(l => l.Source))
        {
            var entry = offered.Find(c => c.Source == link.Source);
            if (entry is null)
            {
                (entry, var missing) = await matcher.ByIdAsync(game, link.Source, ct);
                failed = [.. failed.Union(missing)];
                if (entry is not null && link.Source == game.DetailsSource)
                    candidates = [.. candidates.Take(11).Append(entry).OrderBy(c => !c.Fits)];
            }
            // An assigned entry is never left out, also while its website does not answer.
            if (entry is null)
            {
                entry = new Candidate(link.Source, link.Address ?? GameMatcher.AddressOf(link.Source) ?? "");
                entry.Add(link.Name);
            }
            assigned[link.Source] = Info(entry, matcher);
        }
        // The choice is the best one, wherever the order of the shops put it.
        if (result.Choice is { } best && candidates.Remove(best))
            candidates.Insert(0, best);
        var infos = GameMatcher.WithWikipedia(game, candidates).Select(c => Info(c, matcher)).ToList();
        return Results.Ok(new MatchDetails(
            game.Folder, game.DetailsSource, game.MatchState, infos.Find(c => c.Source == game.DetailsSource), infos,
            TitleMatch.SearchTerm(game.Title), media.UnknownPictures(game), ProblemOf(failed),
            [.. game.TextLinks().Select(l => assigned[l.Source])], [.. game.PictureEntries.Select(l => assigned[l.Source])],
            game.OwnDescription is not null || game.OwnDescriptionEn is not null,
            [.. GameMedia.Kinds.Select(kind => new PictureKind(
                kind, media.StateOf(game, kind).ToString().ToLowerInvariant(),
                [.. game.Picks.Where(p => p.Kind == kind).Select(p => p.Id)], LibraryEndpoints.AddressesOf(game, kind)))]));
    }

    private static async Task<IResult> Search(
        Guid id, string? query, ArchieveDb db, GameMatcher matcher, CancellationToken ct)
    {
        var term = query?.Trim() ?? "";
        if (CheckQuery(term) is { } problem)
            return problem;
        if (await FindAsync(id, db, ct) is not { } game)
            return NoGame();
        var result = await matcher.FindAsync(game, term, ct);
        return Results.Ok(new CandidateSearch(
            [.. GameMatcher.WithWikipedia(game, result.Candidates).Select(c => Info(c, matcher))], ProblemOf(result.Failed)));
    }

    private static async Task<IResult> Preview(
        Guid id, string source, ArchieveDb db, GameMatcher matcher, DetailsFetcher fetcher, PictureOffers offers,
        CancellationToken ct)
    {
        if (!GameMatcher.IsSource(source))
            return NoEntry();
        if (await FindAsync(id, db, ct) is not { } game)
            return NoGame();
        var (entry, failed) = await matcher.ByIdAsync(game, source, ct);
        var answered = entry is not null;
        List<SourceText> texts = [];
        if (entry is not null)
        {
            (texts, var silent) = await fetcher.TextsOfAsync(game, entry, ct);
            failed = [.. failed.Union(silent)];
        }
        else if (failed.Count == 0)
            return Problems.NotFound("Diesen Eintrag gibt es nicht.");
        // SteamGridDB may still know an assigned entry while its shop does not answer.
        else if (game.TextLinks().Concat(game.PictureEntries).FirstOrDefault(l => l.Source == source) is { } link)
        {
            entry = new Candidate(link.Source, link.Address ?? "");
            entry.Add(link.Name);
        }
        else
            return Results.Ok(new EntryPreview(null, null, [], ProblemOf(failed)));
        var (pictures, missing) = await offers.OfEntryAsync(game, entry, answered, ct);
        return Results.Ok(new EntryPreview(
            StoreText.Fallback(texts, "de"), StoreText.Fallback(texts, "en"),
            [.. pictures.Select(p => new PreviewPicture(
                p.Id, p.Kind, p.Shop, p.Title, PictureEndpoints.PreviewAddress(id, p.Id)))],
            ProblemOf([.. failed.Union(missing)])));
    }

    private static async Task<IResult> Put(
        Guid id, MatchChange body, ClaimsPrincipal principal, ArchieveDb db, DetailsFetcher fetcher, PictureOffers offers,
        WishList wishes, CancellationToken ct)
    {
        if (body.Mode is not ("entry" or "entries" or "pictures" or "none" or "auto"))
            return Problems.Invalid("Möglich sind die Arten entry, entries, pictures, none und auto.");
        var choosesPictures = body.Mode is "entries" or "pictures";
        if (!choosesPictures && (body.Picks is not null || body.Replace is not null))
            return Problems.Invalid("Einzelne Bilder kannst du nur mit den Arten entries und pictures wählen.");
        var replace = body.Replace ?? [];
        if (PictureEndpoints.Check(body.Picks, replace) is { } wrong)
            return wrong;
        List<string?> texts = body.Mode switch { "entry" => [body.Source], "entries" => [.. body.Texts ?? []], _ => [] };
        List<string?> pictures = body.Mode == "entries" ? [.. body.Pictures ?? []] : [];
        if (body.Mode == "entries" && texts.Count is 0 or > Game.MaxEntries)
            return Problems.Invalid($"Wähle für die Texte 1 bis {Game.MaxEntries} Einträge aus der Suche.");
        if (pictures.Count > Game.MaxEntries)
            return Problems.Invalid($"Wähle für die Bilder höchstens {Game.MaxEntries} Einträge aus der Suche.");
        if (texts.Concat(pictures).Any(s => s is null || !GameMatcher.IsSource(s)))
            return NoEntry();
        if (texts.Distinct().Count() < texts.Count || pictures.Distinct().Count() < pictures.Count)
            return Problems.Invalid("Wähle jeden Eintrag nur einmal.");
        if (pictures.Any(s => s!.StartsWith("wikidata:", StringComparison.Ordinal)))
            return Problems.Invalid("Wikipedia liefert keine Bilder. Wähle dafür einen Eintrag bei Steam oder GOG.");

        var chosen = new Dictionary<string, List<ChosenPicture>>();
        if (choosesPictures && body.Picks is not null)
        {
            if (await FindAsync(id, db, ct) is not { } game)
                return NoGame();
            var known = game.TextLinks().Concat(game.PictureEntries).DistinctBy(l => l.Source).ToList();
            var links = body.Mode == "pictures"
                ? known
                : [.. texts.Concat(pictures).OfType<string>().Distinct()
                    .Select(s => known.Find(l => l.Source == s) ?? new GameLink(s, null, null))];
            (chosen, var problem) = await PictureEndpoints.LoadAsync(game, links, body.Picks, offers, ct);
            if (problem is not null)
                return problem;
        }
        // Allowing to replace the pictures covers the chosen ones too.
        if (body.ReplacePictures)
            replace = [.. GameMedia.Kinds];

        var (result, kind) = await fetcher.ChooseAsync(
            id, body.Mode, [.. texts.OfType<string>()], [.. pictures.OfType<string>()], body.ReplacePictures, chosen, replace);
        switch (result)
        {
            case Choosing.NoGame:
                return NoGame();
            case Choosing.NoEntry:
                return NoEntry();
            case Choosing.NotOffered:
                return PictureEndpoints.NotOffered();
            case Choosing.OwnFile:
                return PictureEndpoints.OwnFile(kind);
            case Choosing.UnknownFile:
                return PictureEndpoints.UnknownFile(kind);
            case Choosing.Stuck:
                return PictureEndpoints.Stuck();
            default:
                // The choice may fulfil a wish.
                await wishes.CheckAsync(CancellationToken.None);
                return await LibraryEndpoints.PageAsync(id, principal, db);
        }
    }

    private static async Task<IResult> Picture(
        string source, HttpContext http, GameMatcher matcher, SteamStore steam, GogCatalog gog, CancellationToken ct)
    {
        var missing = Problems.NotFound("Dieses Bild gibt es nicht.");
        if (!GameMatcher.IsSource(source))
            return missing;
        if (!matcher.ShownPictures.TryGetValue(source, out var picture))
        {
            picture = await ShopPicture.LoadAsync(source, matcher.PictureOf(source), steam, gog, ct);
            if (picture is null)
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

    private static IResult NoEntry() => Problems.Invalid("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche.");

    private static IResult NoGame() => Problems.NotFound("Dieses Spiel gibt es nicht mehr.");

    internal static IResult? CheckQuery(string term) => term.Length is 0 or > MaxQuery || term.Any(char.IsControl)
        ? Problems.Invalid($"Gib einen Titel oder die Adresse eines Eintrags an, höchstens {MaxQuery} Zeichen.")
        : null;

    internal static string? ProblemOf(List<string> failed) => failed.Count == 0
        ? null
        : $"Keine richtige Antwort von {string.Join(" und ", failed)}. Die Liste ist vielleicht nicht vollständig.";

    private static CandidateInfo Info(Candidate c, GameMatcher matcher) => new(
        c.Source, c.Shop, c.Title, c.Year,
        c.Source.StartsWith("steam:", StringComparison.Ordinal) || matcher.PictureOf(c.Source) is not null
            ? $"/api/match/picture/{c.Source}"
            : null,
        c.Address, c.Fits);
}
