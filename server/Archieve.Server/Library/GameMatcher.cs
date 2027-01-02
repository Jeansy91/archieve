using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using System.Web;
using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>An entry online that may be the game.</summary>
public class Candidate(string source, string address)
{
    public string Source => source;
    public string Address { get; set; } = address;

    /// <summary>What the shop and Wikidata call it. The first one is shown.</summary>
    public List<string> Names { get; } = [];

    // Shops often give the year of a re-release, so Wikidata's years count as well.
    public List<int> Years { get; } = [];

    public WikiGame? Entity { get; set; }
    public SteamPage? Page { get; set; }
    public GogProduct? Product { get; set; }
    public IgdbGame? Igdb { get; set; }

    /// <summary>Title and year prove that it is the game.</summary>
    public bool Fits { get; set; }

    public string Title => Names.FirstOrDefault() ?? Source;
    public string Shop => source.StartsWith("steam:", StringComparison.Ordinal) ? "Steam"
        : source.StartsWith("gog:", StringComparison.Ordinal) ? "GOG"
        : source.StartsWith("igdb:", StringComparison.Ordinal) ? "IGDB" : "Wikipedia";
    public int Rank => Shop switch { "Steam" => 0, "GOG" => 1, "IGDB" => 2, _ => 3 };
    public int? Year => Years.Count > 0 ? Years[0] : null;

    public void Add(string? name)
    {
        if (!string.IsNullOrWhiteSpace(name) && !Names.Contains(name))
            Names.Add(name);
    }

    public void Add(int? year)
    {
        if (year is { } known && !Years.Contains(known))
            Years.Add(known);
    }

    public void Add(WikiGame entry)
    {
        Entity = entry;
        // Article titles only name what no shop has: they are no proof for the name of a shop page.
        foreach (var name in Rank == 3 ? entry.Names.Concat(entry.Articles.Values) : entry.Names)
            Add(name);
        foreach (var year in entry.Years)
            Add(year);
    }
}

/// <summary>The outcome of searching a game online.</summary>
/// <param name="Candidates">Best first.</param>
/// <param name="Choice">The sure entry, otherwise the best guess, or null if nothing was found.</param>
/// <param name="Failed">Websites that did not answer.</param>
public record Matching(List<Candidate> Candidates, Candidate? Choice, bool Sure, List<string> Failed)
{
    public bool IsComplete => Failed.Count == 0;
}

/// <summary>
/// Decides which entry online a game is, once for the whole game: covers, details, pictures and texts all follow it.
/// </summary>
public partial class GameMatcher(IServiceScopeFactory scopes, SourcePauses pauses, IgdbSettings igdbSettings)
{
    private const int MaxCandidates = 12;
    // Each one costs a request to Steam, see SteamLimit.
    private const int MaxSteamPages = 3;
    private const int MaxVariants = 4;
    private const int MaxRemembered = 200;
    // IGDB games whose shop pages are looked at, and how many per shop of each.
    private const int MaxIgdbLinked = 2;
    private const int MaxIgdbIds = 2;
    private const int MaxListedIgdb = 5;
    private const string IgdbName = "IGDB";

    // For the next step, which wants the same answers.
    private readonly ConcurrentDictionary<string, Candidate> _entries = new();
    private readonly ConcurrentDictionary<string, SteamPage> _pages = new();
    private readonly ConcurrentDictionary<string, string> _pictures = new();

    /// <summary>Pictures of candidates that the page has asked for.</summary>
    public ConcurrentDictionary<string, byte[]> ShownPictures { get; } = new();

    /// <summary>What admins should know, or null.</summary>
    public string? Problem { get; private set; }

    public SteamPage? PageOf(string source) => _pages.GetValueOrDefault(source);

    /// <summary>The picture of a candidate as the shop names it, if known.</summary>
    public string? PictureOf(string source) => _pictures.GetValueOrDefault(source);

    /// <summary>The entry a game belongs to, as it was just found or else loaded again.</summary>
    /// <returns>Answered is false if its shop did not answer.</returns>
    public async Task<(Candidate Entry, bool Answered)> EntryAsync(Game game, CancellationToken ct) =>
        game.DetailsSource is { } source
            ? await EntryAsync(game, source, game.MatchName, ct)
            : (new Candidate("", ""), true);

    /// <summary>Any entry of a game, see <see cref="EntryAsync(Game, CancellationToken)"/>.</summary>
    /// <param name="name">What it is called, for when its shop does not answer.</param>
    public async Task<(Candidate Entry, bool Answered)> EntryAsync(Game game, string source, string? name, CancellationToken ct)
    {
        // Without the access, IGDB does not count as answering.
        if (_entries.GetValueOrDefault(source) is { } known && (known.Igdb is null || igdbSettings.IsConfigured))
            return (known, true);
        var (found, failed) = await ByIdAsync(game, source, ct);
        if (found is not null)
            return (found, true);
        var entry = new Candidate(source, AddressOf(source) ?? "");
        entry.Add(name);
        return (entry, !failed.Contains(entry.Shop));
    }

    /// <summary>Forgets what is remembered about an entry, so that it is asked again.</summary>
    public void Forget(string source)
    {
        _entries.TryRemove(source, out _);
        _pages.TryRemove(source, out _);
    }

    /// <summary>
    /// Searches for the game, and by other spellings if nothing is sure. IGDB is only asked if that did not make it
    /// sure.
    /// </summary>
    /// <param name="forAdmin">Lists what IGDB has also for a sure game, which does not change the choice.</param>
    public async Task<Matching> DecideAsync(Game game, CancellationToken ct, bool forAdmin = false)
    {
        var result = await SearchAsync(game, game.Title, ct);
        // The other spellings only widen what is looked at. What counts as proof stays the same.
        foreach (var term in Variants(game.Title).Take(MaxVariants))
        {
            if (result.Sure || !result.IsComplete || result.Candidates.Any(c => c.Fits))
                break;
            var more = await SearchAsync(game, term, ct);
            var candidates = Ordered(
                [.. result.Candidates, .. more.Candidates.Where(c => result.Candidates.All(k => k.Source != c.Source))],
                GameEvidence.TitleOf(game));
            var (choice, sure) = Choose(game, candidates, result.Choice ?? more.Choice);
            result = new(candidates, choice, sure, [.. result.Failed.Concat(more.Failed).Distinct()]);
        }
        List<Candidate> igdb = [];
        if (!result.Sure && igdbSettings.IsConfigured)
            (result, igdb) = await WithIgdbAsync(game, result, ct);
        if (result is { IsComplete: true, Choice: { } chosen })
            Remember(_entries, chosen.Source, chosen);
        Problem = result.IsComplete
            ? null
            : $"Keine richtige Antwort von {string.Join(" und ", result.Failed)}. Archieve versucht es später wieder.";
        if (!forAdmin)
            return result;
        if (result.Sure && igdbSettings.IsConfigured)
        {
            var failed = new List<string>();
            igdb = await SearchIgdbAsync(game, failed, ct);
            result = result with { Failed = [.. result.Failed.Union(failed)] };
        }
        return result with { Candidates = Listed(result.Candidates, igdb) };
    }

    // The result with what IGDB knows, and its entries for the list.
    private async Task<(Matching Result, List<Candidate> Igdb)> WithIgdbAsync(Game game, Matching result, CancellationToken ct)
    {
        var failed = result.Failed.ToList();
        var found = await SearchIgdbAsync(game, failed, ct);
        if (found.Count == 0)
            return (result with { Failed = [.. failed.Distinct()] }, found);

        var candidates = result.Candidates.ToList();
        await LinkShopsAsync(candidates, found, failed, ct);
        candidates.AddRange(found);
        foreach (var candidate in candidates)
            candidate.Fits = GameEvidence.IsSure(game, candidate);
        var guess = result.Choice ?? TitleMatch.Best(game.Title, found, c => c.Title);
        candidates = Ordered(candidates, GameEvidence.TitleOf(game));
        var (choice, sure) = Choose(game, candidates, guess);
        return (new(candidates, choice, sure, [.. failed.Distinct()]), found);
    }

    // IGDB's entries for the title, and for other spellings until one of them fits.
    private async Task<List<Candidate>> SearchIgdbAsync(Game game, List<string> failed, CancellationToken ct)
    {
        var found = new List<Candidate>();
        foreach (var term in Variants(game.Title).Take(MaxVariants).Prepend(game.Title))
        {
            var hits = await IgdbHitsAsync(game, term, failed, ct);
            found.AddRange(hits.Where(h => found.All(c => c.Source != h.Source)));
            if (failed.Contains(IgdbName) || found.Any(c => c.Fits))
                break;
        }
        return found;
    }

    private async Task<List<Candidate>> IgdbHitsAsync(Game game, string term, List<string> failed, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var igdb = scope.ServiceProvider.GetRequiredService<Igdb>();
        var games = await AskAsync<List<IgdbGame>>(IgdbName, async () => await igdb.SearchAsync(term, ct), failed, ct) ?? [];
        var candidates = games.Select(Of).ToList();

        // Loose hits as with GOG.
        var words = TitleMatch.KeyWords(game.Title);
        if (words.Count > 0)
        {
            words.UnionWith(TitleMatch.KeyWords(term));
            candidates.RemoveAll(c => !c.Names.Any(n => TitleMatch.HasAny(words, n)));
        }
        foreach (var candidate in candidates)
            candidate.Fits = GameEvidence.IsSure(game, candidate);
        return candidates;
    }

    private Candidate Of(IgdbGame game)
    {
        var candidate = new Candidate($"igdb:{game.Id}", game.Url) { Igdb = game };
        foreach (var name in game.Names)
            candidate.Add(name);
        foreach (var year in game.Years)
            candidate.Add(year);
        if (game.CoverAddress is { } cover)
            Remember(_pictures, candidate.Source, cover);
        return candidate;
    }

    // IGDB names the shop pages of a game, also of one that a shop only knows by another title. A page counts only
    // if it is called like the game: IGDB also links demos, DLC and soundtracks.
    private async Task LinkShopsAsync(
        List<Candidate> candidates, List<Candidate> found, List<string> failed, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var steam = scope.ServiceProvider.GetRequiredService<SteamStore>();
        var gog = scope.ServiceProvider.GetRequiredService<GogCatalog>();
        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();

        foreach (var known in found.Where(c => c.Fits).Take(MaxIgdbLinked).Select(c => c.Igdb!))
        {
            bool IsNamed(string? name) => name is not null && known.Names.Any(n => TitleMatch.IsSame(n, name));
            // Those already among the candidates first.
            IEnumerable<long> Few(List<long> ids, string shop) =>
                ids.OrderBy(id => candidates.All(c => c.Source != $"{shop}:{id}")).Take(MaxIgdbIds).ToList();
            void Keep(Candidate candidate)
            {
                if (!candidates.Contains(candidate))
                    candidates.Add(candidate);
                foreach (var name in known.Names)
                    candidate.Add(name);
                foreach (var year in known.Years)
                    candidate.Add(year);
            }

            foreach (var id in Few(known.SteamIds, "steam"))
            {
                var candidate = candidates.Find(c => c.Source == $"steam:{id}") ?? new Candidate($"steam:{id}", SteamAddress(id));
                if (candidate.Page is null)
                    await LoadSteamAsync(steam, wikipedia, candidate, failed, ct);
                if (IsNamed(candidate.Page?.Name))
                    Keep(candidate);
            }
            foreach (var id in Few(known.GogIds, "gog"))
            {
                var present = candidates.Find(c => c.Source == $"gog:{id}");
                if (present?.Product is { } product)
                {
                    if (IsNamed(product.Title))
                        Keep(present);
                    continue;
                }
                var page = await AskAsync("GOG", () => gog.ProductAsync($"{id}", ct), failed, ct);
                if (page is null || !IsNamed(page.Title))
                    continue;
                var candidate = present ?? new Candidate($"gog:{id}", GogAddress(page.Slug));
                Add(candidate, page);
                if (candidate.Entity is null)
                    await LinkAsync(wikipedia, candidate, failed, ct);
                Keep(candidate);
            }
        }
    }

    // The order of the websites may have left no room for IGDB, but an admin chooses from its entries too.
    private static List<Candidate> Listed(List<Candidate> candidates, List<Candidate> igdb) =>
    [
        .. candidates,
        .. igdb.Where(i => candidates.All(c => c.Source != i.Source)).OrderBy(i => !i.Fits)
            .Take(Math.Max(0, MaxListedIgdb - candidates.Count(c => c.Shop == IgdbName))),
    ];

    /// <summary>One search for `term`, judged by the game's own title.</summary>
    public async Task<Matching> SearchAsync(Game game, string term, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var steam = scope.ServiceProvider.GetRequiredService<SteamStore>();
        var gog = scope.ServiceProvider.GetRequiredService<GogCatalog>();
        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        var candidates = new List<Candidate>();
        var failed = new List<string>();

        var apps = await AskAsync<List<SteamApp>>("Steam", async () => await steam.SearchAsync(term, ct), failed, ct) ?? [];
        foreach (var app in apps)
            Get(candidates, $"steam:{app.Id}", SteamAddress(app.Id)).Add(app.Name);
        var products = await AskAsync<List<GogProduct>>("GOG", async () => await gog.ProductsAsync(term, ct), failed, ct) ?? [];
        foreach (var product in products)
            Add(Get(candidates, $"gog:{product.Id}", GogAddress(product.Slug)), product);

        // An admin may search by another title than the game's own. That only widens what is looked at.
        bool Wanted(IEnumerable<string> names) => Named(game, names) || names.Any(n => TitleMatch.IsSame(term, n));

        // Wikidata knows the names in other languages and leads to the shop pages.
        var entries = await AskAsync<List<WikiGame>>("Wikipedia", async () => await wikipedia.SearchByTitleAsync(term, ct), failed, ct) ?? [];
        foreach (var entry in entries.Where(e => Wanted(e.Names.Concat(e.Articles.Values))))
        {
            var linked = false;
            foreach (var id in entry.SteamIds.Take(2))
            {
                Get(candidates, $"steam:{id}", SteamAddress(id)).Add(entry);
                linked = true;
            }
            foreach (var slug in entry.GogSlugs.Take(2))
            {
                var product = products.FirstOrDefault(p => p.Slug == slug)
                    ?? (await AskAsync<List<GogProduct>>("GOG", async () => await gog.ProductsAsync(slug.Replace('_', ' '), ct), failed, ct))
                        ?.FirstOrDefault(p => p.Slug == slug);
                if (product is null)
                    continue;
                var candidate = Get(candidates, $"gog:{product.Id}", GogAddress(slug));
                Add(candidate, product);
                candidate.Add(entry);
                linked = true;
            }
            if (!linked)
                Get(candidates, $"wikidata:{entry.Id}", WikidataAddress(entry.Id)).Add(entry);
        }

        // Steam tells the year only on the page of a game.
        var named = candidates.Where(c => c.Rank == 0 && Wanted(c.Names)).Take(MaxSteamPages).ToList();
        if (named.Count == 0 && candidates.Find(c => c.Rank == 0) is { Entity: null } first)
        {
            // Wikidata may know the top hit by the game's title.
            await LinkAsync(wikipedia, first, failed, ct);
            if (Named(game, first.Names))
                named.Add(first);
        }
        foreach (var candidate in named)
            await LoadSteamAsync(steam, wikipedia, candidate, failed, ct);
        foreach (var candidate in candidates.Where(c => c.Rank == 1 && c.Entity is null && Wanted(c.Names)).Take(MaxSteamPages))
            await LinkAsync(wikipedia, candidate, failed, ct);

        // GOG's search is loose and hits on "Definitive Edition" alone. Steam's is not: it also knows foreign titles.
        var words = TitleMatch.KeyWords(game.Title);
        if (words.Count > 0)
        {
            words.UnionWith(TitleMatch.KeyWords(term));
            candidates.RemoveAll(c => c.Rank == 1 && c.Entity is null && !c.Names.Any(n => TitleMatch.HasAny(words, n)));
        }

        foreach (var candidate in candidates)
            candidate.Fits = GameEvidence.IsSure(game, candidate);
        // The best loose hit, as shops order them.
        var guess = TitleMatch.Best(game.Title, candidates.Where(c => c.Rank == 0).ToList(), c => c.Title)
            ?? TitleMatch.Best(game.Title, candidates.Where(c => c.Rank == 1).ToList(), c => c.Title);
        candidates = Ordered(candidates, GameEvidence.TitleOf(game), term);
        var (choice, sure) = Choose(game, candidates, guess);
        return new(candidates, choice, sure, [.. failed.Distinct()]);
    }

    /// <summary>One entry by its source, null if it does not exist.</summary>
    public async Task<(Candidate? Found, List<string> Failed)> ByIdAsync(Game game, string source, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var steam = scope.ServiceProvider.GetRequiredService<SteamStore>();
        var gog = scope.ServiceProvider.GetRequiredService<GogCatalog>();
        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        var igdb = scope.ServiceProvider.GetRequiredService<Igdb>();
        var entry = new Entry(game.Title, source, null);
        var failed = new List<string>();
        Candidate? found = null;
        if (entry.SteamId is { } app)
        {
            var candidate = new Candidate(source, SteamAddress(app));
            await LoadSteamAsync(steam, wikipedia, candidate, failed, ct);
            found = candidate.Page is null ? null : candidate;
        }
        else if (entry.GogId is { } id)
        {
            var page = await AskAsync("GOG", () => gog.ProductAsync(id, ct), failed, ct);
            if (page is not null)
            {
                found = new Candidate(source, GogAddress(page.Slug));
                Add(found, page);
                await LinkAsync(wikipedia, found, failed, ct);
            }
        }
        else if (entry.IgdbId is { } number)
        {
            // Without the access nobody knows whether there is such a game.
            if (!igdb.IsConfigured)
                failed.Add(IgdbName);
            else if (await AskAsync(IgdbName, () => igdb.ByIdAsync(number, ct), failed, ct) is { } known)
                found = Of(known);
        }
        else if (Wikidata().Match(source) is { Success: true } match)
        {
            var known = await AskAsync("Wikipedia", () => wikipedia.ByIdAsync(match.Groups[1].Value, ct), failed, ct);
            if (known is not null)
            {
                found = new Candidate(source, WikidataAddress(known.Id));
                found.Add(known);
            }
        }
        if (found is not null)
        {
            found.Fits = GameEvidence.IsSure(game, found);
            if (failed.Count == 0)
                Remember(_entries, source, found);
        }
        return (found, failed);
    }

    /// <summary>The entries an address or id names, or those a search for the title finds.</summary>
    /// <param name="forAdmin">IGDB is only asked for admins: a wish cannot be one of its entries.</param>
    public async Task<Matching> FindAsync(Game game, string query, CancellationToken ct, bool forAdmin = false)
    {
        await using var scope = scopes.CreateAsyncScope();
        var gog = scope.ServiceProvider.GetRequiredService<GogCatalog>();
        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        var failed = new List<string>();
        string? source = null;
        WikiGame? article = null;
        Candidate? direct = null;
        var isAddress = true;
        if (IsSource(query))
            source = query;
        else if (Uri.TryCreate(query, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            var path = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uri.Host == "store.steampowered.com" && path is ["app", var app, ..])
                source = $"steam:{app}";
            else if (uri.Host is "www.gog.com" or "gog.com" && Array.IndexOf(path, "game") is var at and >= 0 && at + 1 < path.Length)
            {
                var slug = path[at + 1];
                var product = (await AskAsync<List<GogProduct>>("GOG", async () => await gog.ProductsAsync(slug.Replace('_', ' '), ct), failed, ct))
                    ?.FirstOrDefault(p => p.Slug == slug);
                source = product is null ? null : $"gog:{product.Id}";
            }
            else if (uri.Host is "www.wikidata.org" or "wikidata.org" && path is [.., var item])
                source = $"wikidata:{item}";
            else if (uri.Host.Split('.') is [var language and ("de" or "en"), .., "wikipedia", "org"] && path is ["wiki", .. var page])
            {
                var title = HttpUtility.UrlDecode(string.Join('/', page)).Replace('_', ' ');
                article = await AskAsync("Wikipedia", () => wikipedia.BySitelinkAsync(language, title, ct), failed, ct);
                source = article is null ? null : $"wikidata:{article.Id}";
            }
            else if (uri.Host is "www.igdb.com" or "igdb.com" && path is ["games", var name, ..] && forAdmin)
            {
                var igdb = scope.ServiceProvider.GetRequiredService<Igdb>();
                if (!igdb.IsConfigured)
                    failed.Add(IgdbName);
                else if (await AskAsync(IgdbName, () => igdb.BySlugAsync(name, ct), failed, ct) is { } known)
                {
                    direct = Of(known);
                    direct.Fits = GameEvidence.IsSure(game, direct);
                    Remember(_entries, direct.Source, direct);
                }
            }
        }
        else
            isAddress = false;

        if (!isAddress)
        {
            var result = await SearchAsync(game, query, ct);
            if (!forAdmin || !igdbSettings.IsConfigured)
                return result;
            var silent = new List<string>();
            var hits = await IgdbHitsAsync(game, query, silent, ct);
            return result with { Candidates = Listed(result.Candidates, hits), Failed = [.. result.Failed.Union(silent)] };
        }
        var candidates = new List<Candidate>();
        if (direct is not null)
            candidates.Add(direct);
        // A game that a shop has is named by the shop's entry, Wikipedia's is offered along with it.
        if (source is not null && IsSource(source) && Wikidata().Match(source) is { Success: true } wikidata)
        {
            article ??= await AskAsync("Wikipedia", () => wikipedia.ByIdAsync(wikidata.Groups[1].Value, ct), failed, ct);
            if (article is { SteamIds.Count: > 0 })
                source = $"steam:{article.SteamIds[0]}";
            else if (article is { GogSlugs: [var slug, ..] }
                && (await AskAsync<List<GogProduct>>("GOG", async () => await gog.ProductsAsync(slug.Replace('_', ' '), ct), failed, ct))
                    ?.FirstOrDefault(p => p.Slug == slug) is { } product)
                source = $"gog:{product.Id}";
        }
        if (source is not null && IsSource(source) && (forAdmin || !source.StartsWith("igdb:", StringComparison.Ordinal)))
        {
            var (found, missing) = await ByIdAsync(game, source, ct);
            if (found is not null)
            {
                found.Entity ??= article;
                candidates.Add(found);
            }
            failed.AddRange(missing);
        }
        return new(candidates, candidates.FirstOrDefault(), false, [.. failed.Distinct()]);
    }

    /// <summary>
    /// The candidates and, behind them, Wikipedia's entry of each game they are about that has none of its own there.
    /// Only for admins to choose from: which entry a game gets by itself does not depend on it.
    /// </summary>
    public static List<Candidate> WithWikipedia(Game game, List<Candidate> candidates) =>
    [
        .. candidates,
        .. candidates.Select(c => c.Entity).OfType<WikiGame>().DistinctBy(e => e.Id)
            .Where(e => candidates.All(c => c.Source != $"wikidata:{e.Id}"))
            .Select(e =>
            {
                var candidate = new Candidate($"wikidata:{e.Id}", WikidataAddress(e.Id));
                candidate.Add(e);
                candidate.Fits = GameEvidence.IsSure(game, candidate);
                return candidate;
            }),
    ];

    public static bool IsSource(string source) => SourcePattern().IsMatch(source);

    public static string? AddressOf(string? source) => source?.Split(':') switch
    {
        ["steam", var id] when long.TryParse(id, out var app) => SteamAddress(app),
        ["wikidata", var id] => WikidataAddress(id),
        _ => null,
    };

    private static string SteamAddress(long id) => $"https://store.steampowered.com/app/{id}/";
    private static string GogAddress(string? slug) =>
        slug is null ? "https://www.gog.com/" : $"https://www.gog.com/de/game/{Uri.EscapeDataString(slug)}";
    private static string WikidataAddress(string id) => $"https://www.wikidata.org/wiki/{Uri.EscapeDataString(id)}";

    /// <summary>Candidates whose name fits are the ones worth a closer look.</summary>
    private static bool Named(Game game, IEnumerable<string> names) =>
        names.Any(n => TitleMatch.IsSame(GameEvidence.TitleOf(game), n));

    private Candidate Get(List<Candidate> candidates, string source, string address)
    {
        var found = candidates.Find(c => c.Source == source);
        if (found is null)
            candidates.Add(found = new Candidate(source, address));
        return found;
    }

    private void Add(Candidate candidate, GogProduct product)
    {
        candidate.Product = product;
        candidate.Add(product.Title);
        candidate.Add(StoreText.YearIn(product.ReleaseDate));
        if (product.Cover is not null)
            Remember(_pictures, candidate.Source, product.Cover);
    }

    private async Task LoadSteamAsync(
        SteamStore steam, Wikipedia wikipedia, Candidate candidate, List<string> failed, CancellationToken ct)
    {
        var id = StoreText.IdIn(candidate.Source, "steam")!.Value;
        candidate.Page = PageOf(candidate.Source)
            ?? await AskAsync("Steam", () => steam.PageAsync(id, "german", ct), failed, ct);
        if (candidate.Page is not { } page)
            return;
        Remember(_pages, candidate.Source, page);
        if (page.HeaderImage is not null)
            Remember(_pictures, candidate.Source, page.HeaderImage);
        candidate.Add(page.Name);
        candidate.Add(StoreText.YearIn(page.ReleaseDate?.Date));
        if (candidate.Entity is null)
            await LinkAsync(wikipedia, candidate, failed, ct);
    }

    // What Wikidata says about a shop page.
    private async Task LinkAsync(Wikipedia wikipedia, Candidate candidate, List<string> failed, CancellationToken ct)
    {
        var claim = candidate.Rank == 0 ? $"P1733={StoreText.IdIn(candidate.Source, "steam")}"
            : candidate.Address.Split("/game/") is [_, var slug] ? $"P2725=game/{slug}" : null;
        if (claim is null)
            return;
        var title = candidate.Title;
        if (await AskAsync("Wikipedia", () => wikipedia.FindByClaimAsync(claim, title, ct), failed, ct) is { } entry)
            candidate.Add(entry);
    }

    private async Task<T?> AskAsync<T>(string name, Func<Task<T?>> ask, List<string> failed, CancellationToken ct) where T : class
    {
        var (found, answered) = await pauses.AskAsync(name, ask, ct);
        if (!answered)
            failed.Add(name);
        return found;
    }

    private static void Remember<T>(ConcurrentDictionary<string, T> cache, string key, T value)
    {
        if (cache.Count >= MaxRemembered)
            cache.Clear();
        cache[key] = value;
    }

    // Proven ones first, then by how close the name is to one of the titles, Steam, GOG, IGDB, Wikidata in that order, then
    // as the websites ordered them. Closeness leaves the proven ones alone: Choose goes by their order.
    private static List<Candidate> Ordered(List<Candidate> candidates, params string[] titles) =>
    [
        .. candidates.OrderBy(c => !c.Fits)
            .ThenBy(c => c.Fits ? 0 : c.Names.SelectMany(n => titles.Select(t => TitleMatch.Distance(t, n))).DefaultIfEmpty(2).Min())
            .ThenBy(c => c.Rank)
            .Take(MaxCandidates),
    ];

    private static (Candidate? Choice, bool Sure) Choose(Game game, List<Candidate> candidates, Candidate? guess)
    {
        var proven = candidates.Where(c => c.Fits).ToList();
        if (proven.Count == 0)
            return (guess, false);
        // Several proven entries may be the same game in several shops, or an original and its remake.
        var games = new List<List<Candidate>>();
        foreach (var candidate in proven)
        {
            if (games.Find(g => g.Any(other => IsSameGame(other, candidate))) is { } group)
                group.Add(candidate);
            else
                games.Add([candidate]);
        }
        if (games.Count > 1)
        {
            if (game.Year is not { } year)
                return (proven[0], false);
            var nearest = games.Select(g => (Games: g, Off: g.SelectMany(c => c.Years).Select(y => Math.Abs(y - year)).DefaultIfEmpty(int.MaxValue).Min()))
                .OrderBy(g => g.Off).ToList();
            if (nearest[0].Off == nearest[1].Off)
                return (proven[0], false);
            return (nearest[0].Games[0], true);
        }
        return (games[0][0], true);

        static bool IsSameGame(Candidate a, Candidate b) =>
            a.Entity is not null && a.Entity.Id == b.Entity?.Id || a.Rank != b.Rank && YearsAgree(a, b);

        static bool YearsAgree(Candidate a, Candidate b) =>
            a.Years.Count == 0 || b.Years.Count == 0 || a.Years.Any(x => b.Years.Any(y => Math.Abs(x - y) <= 1));
    }

    /// <summary>Other ways to write a title, for searches that found nothing with it.</summary>
    private static IEnumerable<string> Variants(string title)
    {
        var term = TitleMatch.SearchTerm(title);
        var parts = Separator().Split(term, 2);
        string[] variants =
        [
            TitleMatch.WithoutEditionWords(term),
            parts[0],
            TitleMatch.OtherNumbers(term),
            term.Replace("ae", "ä").Replace("oe", "ö").Replace("ue", "ü"),
            term.Replace("ä", "ae").Replace("ö", "oe").Replace("ü", "ue"),
        ];
        // Spellings that lead to the same query would only cost requests.
        return variants.Select(v => v.Trim())
            .Where(v => v.Length > 1 && !TitleMatch.Query(v).Equals(TitleMatch.Query(term), StringComparison.OrdinalIgnoreCase))
            .DistinctBy(TitleMatch.Query, StringComparer.OrdinalIgnoreCase);
    }

    [GeneratedRegex(@"^wikidata:(Q[1-9][0-9]{0,11})\z")]
    private static partial Regex Wikidata();

    [GeneratedRegex(@"^((steam|gog|igdb):[1-9][0-9]{0,11}|wikidata:Q[1-9][0-9]{0,11})\z")]
    private static partial Regex SourcePattern();

    [GeneratedRegex(@":| - ")]
    private static partial Regex Separator();
}
