using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>One picture online that an admin can choose.</summary>
/// <param name="Kind">One of <see cref="GameMedia.Kinds"/>.</param>
/// <param name="Shop">"Steam", "GOG", "IGDB" or "SteamGridDB".</param>
/// <param name="Title">What the entry is called.</param>
/// <param name="Preview">The address of a small version, or of the picture itself.</param>
/// <param name="Full">The address of what is saved.</param>
public record PictureOffer(string Id, string Kind, string Shop, string Title, string Preview, string Full);

/// <summary>
/// The pictures that the entries of a game offer. Callers only name ids: which addresses are loaded is decided here.
/// </summary>
public partial class PictureOffers(IServiceScopeFactory scopes, GameMatcher matcher, SourcePauses pauses)
{
    private const int MaxPerGrid = 20;
    private const int MaxRemembered = 5000;

    private readonly ConcurrentDictionary<(Guid Game, string Id), PictureOffer> _listed = new();

    public static bool IsId(string id) => IdPattern().IsMatch(id);

    /// <summary>Whether a picture comes from one of these entries of a shop. Never true for SteamGridDB.</summary>
    public static bool IsFrom(string id, IEnumerable<string> sources) =>
        sources.Any(s => id.StartsWith(s.Replace(':', '-') + "-", StringComparison.Ordinal));

    /// <summary>
    /// Whether a picture may be chosen for a game with these entries. Pictures of SteamGridDB always may.
    /// </summary>
    public static bool IsChoosable(string id, IEnumerable<string> sources) =>
        id.StartsWith("steamgriddb-", StringComparison.Ordinal) || IsFrom(id, sources);

    public PictureOffer? Find(Guid game, string id) => _listed.GetValueOrDefault((game, id));

    /// <summary>
    /// Lists the offers of these entries again, because a restart forgets them. Without entries, SteamGridDB is asked
    /// for the title.
    /// </summary>
    public async Task ListAsync(Game game, List<GameLink> links, CancellationToken ct)
    {
        if (links.Count == 0)
            await OfEntryAsync(game, null, answered: false, ct);
        foreach (var link in links)
        {
            var (entry, answered) = await matcher.EntryAsync(game, link.Source, link.Name, ct);
            await OfEntryAsync(game, entry, answered, ct);
        }
    }

    /// <summary>The pictures of one entry, which need not belong to the game.</summary>
    /// <param name="entry">Null for a game without entries.</param>
    /// <param name="answered">False if the shop of the entry did not answer, then only SteamGridDB is asked.</param>
    /// <returns>Failed names the websites that did not answer.</returns>
    public async Task<(List<PictureOffer> Offers, List<string> Failed)> OfEntryAsync(
        Game game, Candidate? entry, bool answered, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var grid = scope.ServiceProvider.GetRequiredService<SteamGridDb>();
        var failed = new List<string>();
        var offers = new List<PictureOffer>();
        if (entry is not null && answered)
            offers.AddRange(await OfShopAsync(scope, game, entry, failed, ct));
        else if (entry is not null)
            failed.Add(entry.Shop);

        if (grid.IsConfigured)
        {
            var name = entry?.Names.FirstOrDefault();
            var asked = new Entry(game.Title, entry?.Source, name);
            var title = name ?? game.Title;
            offers.AddRange(await AskAsync(grid.Name, async () =>
            {
                var found = new List<PictureOffer>();
                foreach (var kind in GameMedia.Kinds.Where(k => k != GameMedia.ScreenshotKind))
                    foreach (var image in (await grid.ImagesAsync(kind, asked, ct)).Take(MaxPerGrid))
                        if (SteamGridDb.FullOf(kind, image) is { } full)
                            found.Add(Offer($"steamgriddb-{image.Id}", kind, grid.Name, title, image.Thumb ?? full, full));
                return found;
            }, failed, ct));
        }

        // Screenshots can serve as banner too, behind the real ones.
        offers.AddRange(offers.Where(o => o.Kind == GameMedia.ScreenshotKind).ToList().Select(o =>
            Offer(o.Id[..o.Id.LastIndexOf('-')], PictureStore.Banner, o.Shop, o.Title, o.Preview, o.Full)));
        offers = [.. offers.DistinctBy(o => (o.Kind, o.Full))];
        Remember(game.Id, offers);
        return (offers, [.. failed.Distinct()]);
    }

    /// <summary>Loads an address of an offer. Null if that is no picture Archieve can use, or the website does not answer.</summary>
    public async Task<byte[]?> LoadAsync(PictureOffer offer, string address, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        try
        {
            var picture = await (offer.Shop switch
            {
                "Steam" => services.GetRequiredService<SteamStore>().PictureAsync(address, ct),
                "GOG" => services.GetRequiredService<GogCatalog>().PictureAsync(address, ct),
                "IGDB" => services.GetRequiredService<Igdb>().PictureAsync(address, ct),
                _ => services.GetRequiredService<SteamGridDb>().PictureAsync(address, ct),
            });
            return picture is { Length: <= (int)PictureStore.MaxBytes } && PictureStore.TypeOf(picture) is not null ? picture : null;
        }
        catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private async Task<List<PictureOffer>> OfShopAsync(
        AsyncServiceScope scope, Game game, Candidate entry, List<string> failed, CancellationToken ct)
    {
        var title = entry.Names.FirstOrDefault() ?? game.Title;
        var asked = new Entry(game.Title, entry.Source, entry.Names.FirstOrDefault());
        if (asked.SteamId is { } app)
        {
            var steam = scope.ServiceProvider.GetRequiredService<SteamStore>();
            entry.Page ??= matcher.PageOf(entry.Source);
            if (entry.Page is null)
            {
                var (page, answered) = await pauses.AskAsync(
                    steam.Name + DetailsFetcher.ArtOnly, () => steam.PageAsync(app, "german", ct), ct);
                entry.Page = page;
                if (!answered)
                    failed.Add(steam.Name);
            }
            var offers = new List<PictureOffer> { Steam(GameMedia.CoverKind, SteamStore.CoverAddress(app)) };
            if (entry.Page?.HeaderImage is { } header)
                offers.Add(Steam(GameMedia.CoverKind, header));
            offers.Add(Steam(PictureStore.Banner, SteamStore.BannerAddress(app)));
            offers.Add(Steam(PictureStore.Logo, SteamStore.LogoAddress(app)));
            offers.AddRange((entry.Page?.Screenshots ?? []).Select(s => Steam(GameMedia.ScreenshotKind, s.Full, s.Thumbnail)));
            return offers;

            PictureOffer Steam(string kind, string full, string? preview = null) =>
                Offer($"steam-{app}", kind, steam.Name, title, preview ?? full, full);
        }
        if (asked.IgdbId is { } number)
            return await OfIgdbAsync(scope.ServiceProvider.GetRequiredService<Igdb>(), entry, number, title, failed, ct);
        if (asked.GogId is not { } id)
            return [];
        var gog = scope.ServiceProvider.GetRequiredService<GogCatalog>();
        return await AskAsync(gog.Name, async () =>
        {
            var offers = new List<PictureOffer>();
            if (await gog.CoverAddressAsync(asked, ct) is { } cover)
                offers.Add(Gog(GameMedia.CoverKind, cover, cover));
            offers.AddRange((await gog.ScreenshotAddressesAsync(id, ct)).Select(s => Gog(GameMedia.ScreenshotKind, s.Large, s.Small)));
            return offers;
        }, failed, ct);

        PictureOffer Gog(string kind, string full, string preview) => Offer($"gog-{id}", kind, gog.Name, title, preview, full);
    }

    private async Task<List<PictureOffer>> OfIgdbAsync(
        Igdb igdb, Candidate entry, long number, string title, List<string> failed, CancellationToken ct) =>
        await AskAsync(igdb.Name, async () =>
        {
            if ((entry.Igdb ??= await igdb.ByIdAsync(number, ct)) is not { } known)
                return [];
            List<PictureOffer> offers =
            [
                .. known.Covers().Take(MaxPerGrid).Select(c => Igdb(GameMedia.CoverKind, c.Full, c.Preview)),
                .. known.Banners().Take(MaxPerGrid).Select(b => Igdb(PictureStore.Banner, b.Full, b.Preview)),
                .. known.Logos().Take(MaxPerGrid).Select(l => Igdb(PictureStore.Logo, l, l)),
                .. known.Shots().Take(MaxPerGrid).Select(s => Igdb(GameMedia.ScreenshotKind, s.Full, s.Preview)),
            ];
            return offers;

            PictureOffer Igdb(string kind, string full, string preview) =>
                Offer($"igdb-{number}", kind, igdb.Name, title, preview, full);
        }, failed, ct);

    private async Task<List<PictureOffer>> AskAsync(
        string name, Func<Task<List<PictureOffer>?>> ask, List<string> failed, CancellationToken ct)
    {
        var (found, answered) = await pauses.AskAsync(name + DetailsFetcher.ArtOnly, ask, ct);
        if (!answered)
            failed.Add(name);
        return found ?? [];
    }

    private static PictureOffer Offer(string origin, string kind, string shop, string title, string preview, string full) =>
        new($"{origin}-{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(kind + full)))[..12]}",
            kind, shop, title, preview, full);

    private void Remember(Guid game, List<PictureOffer> offers)
    {
        if (_listed.Count + offers.Count > MaxRemembered)
            _listed.Clear();
        foreach (var offer in offers)
            _listed[(game, offer.Id)] = offer;
    }

    [GeneratedRegex(@"^(steam|gog|igdb|steamgriddb)-[0-9]{1,19}-[0-9a-f]{12}\z")]
    private static partial Regex IdPattern();
}
