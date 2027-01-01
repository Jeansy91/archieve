using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

/// <summary>What an admin can choose from.</summary>
/// <param name="Kinds">Always all kinds: cover, banner, logo, screenshots.</param>
public record PictureChoices(List<KindChoice> Kinds, string? Problem);

/// <summary>What a game has and could have of one kind.</summary>
/// <param name="State">"free", "unknown" or "own", see <see cref="PictureState"/>.</param>
/// <param name="IsPicked">An admin chose this kind by hand.</param>
/// <param name="Current">The addresses of what the game has now.</param>
public record KindChoice(string Kind, string State, bool IsPicked, List<string> Current, List<OfferInfo> Offers);

/// <summary>A picture on offer.</summary>
/// <param name="Preview">Address on this server, because the page loads no pictures from elsewhere.</param>
/// <param name="Picked">The place in what was chosen by hand, starting with 1, or null.</param>
public record OfferInfo(string Id, string Shop, string Title, string Preview, int? Picked);

/// <summary>Ids of offers. Missing leaves a kind as it is, an empty list lets Archieve choose again.</summary>
/// <param name="Replace">Kinds whose files of unknown origin may be replaced.</param>
public record PictureChange(
    List<string>? Cover = null, List<string>? Banner = null, List<string>? Logo = null, List<string>? Screenshots = null,
    List<string>? Replace = null);

/// <summary>Choosing the pictures of a game one by one, for admins only.</summary>
public static class PictureEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/games/{id:guid}/pictures").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("/offers", List);
        admin.MapGet("/offers/{offerId}", Preview);
        admin.MapPut("", Put);
    }

    public static string PreviewAddress(Guid game, string offer) => $"/api/games/{game}/pictures/offers/{offer}";

    private static async Task<IResult> List(
        Guid id, ArchieveDb db, PictureOffers offers, GameMedia media, CancellationToken ct)
    {
        if (await FindAsync(id, db, ct) is not { } game)
            return NoGame();
        var (found, failed) = await offers.OfGameAsync(game, ct);
        var picked = game.Picks.GroupBy(p => p.Kind)
            .SelectMany(kind => kind.Select((pick, i) => (pick.Id, Place: i + 1))).ToDictionary(p => p.Id, p => p.Place);
        return Results.Ok(new PictureChoices(
            [.. GameMedia.Kinds.Select(kind => new KindChoice(
                kind, media.StateOf(game, kind).ToString().ToLowerInvariant(), game.IsPicked(kind),
                LibraryEndpoints.AddressesOf(game, kind),
                [.. found.Where(o => o.Kind == kind)
                    .Select(o => new OfferInfo(o.Id, o.Shop, o.Title, PreviewAddress(id, o.Id), picked.TryGetValue(o.Id, out var place) ? place : null))]))],
            MatchEndpoints.ProblemOf(failed)));
    }

    private static async Task<IResult> Preview(
        Guid id, string offerId, HttpContext http, PictureOffers offers, CancellationToken ct)
    {
        if (offers.Find(id, offerId) is not { } offer || await offers.LoadAsync(offer, offer.Preview, ct) is not { } picture)
            return Problems.NotFound("Dieses Bild gibt es nicht.");
        http.Response.Headers.CacheControl = "private, max-age=86400";
        return Results.Bytes(picture, PictureStore.TypeOf(picture));
    }

    private static async Task<IResult> Put(
        Guid id, PictureChange body, ClaimsPrincipal principal, ArchieveDb db, PictureOffers offers, DetailsFetcher fetcher,
        CancellationToken ct)
    {
        var replace = body.Replace ?? [];
        if (replace.Any(k => !GameMedia.Kinds.Contains(k)))
            return Problems.Invalid("Möglich sind die Arten cover, banner, logo und screenshots.");
        // In the order of GameMedia.Kinds.
        var wanted = GameMedia.Kinds.Zip([body.Cover, body.Banner, body.Logo, body.Screenshots])
            .Where(w => w.Second is not null).Select(w => (Kind: w.First, Ids: w.Second!)).ToList();
        foreach (var (kind, ids) in wanted)
        {
            if (kind == GameMedia.ScreenshotKind && (ids.Count > GameMedia.MaxScreenshots || ids.Distinct().Count() < ids.Count))
                return Problems.Invalid($"Wähle 1 bis {GameMedia.MaxScreenshots} verschiedene Spielbilder.");
            if (kind != GameMedia.ScreenshotKind && ids.Count > 1)
                return Problems.Invalid("Wähle für Cover, Banner und Logo jeweils genau ein Bild.");
        }
        if (await FindAsync(id, db, ct) is not { } game)
            return NoGame();

        // A restart forgets what was listed.
        if (wanted.SelectMany(w => w.Ids).Any(i => i is null || offers.FindChoosable(id, i) is null))
            await offers.OfGameAsync(game, ct);
        var found = new List<(string Kind, List<PictureOffer> Offers)>();
        foreach (var (kind, ids) in wanted)
        {
            var known = ids.Select(i => i is null ? null : offers.FindChoosable(id, i)).ToList();
            if (known.Any(o => o?.Kind != kind))
                return Problems.Invalid("Dieses Bild wird nicht angeboten. Lade die Auswahl neu und wähle noch einmal.");
            found.Add((kind, [.. known.OfType<PictureOffer>()]));
        }

        // All of them first, so that a picture that fails changes nothing.
        var chosen = new Dictionary<string, List<ChosenPicture>>();
        foreach (var (kind, list) in found)
        {
            var pictures = chosen[kind] = [];
            foreach (var offer in list)
            {
                if (await offers.LoadAsync(offer, offer.Full, ct) is not { } content)
                {
                    return Problems.Conflict($"Ein Bild von {offer.Shop} lässt sich gerade nicht laden. Es wurde nichts geändert. "
                        + "Wähle ein anderes oder versuche es später noch einmal.");
                }
                pictures.Add(new(offer.Id, content));
            }
        }

        return await fetcher.PickAsync(id, chosen, replace) switch
        {
            null => await LibraryEndpoints.PageAsync(id, principal, db),
            (PickError.OwnFile, var kind) => Problems.Invalid(OwnFile(kind)),
            (PickError.UnknownFile, var kind) => Problems.Invalid(UnknownFile(kind)),
            (PickError.Stuck, _) => Problems.Conflict(
                "Archieve kann die alten Bilder im Spielordner nicht ersetzen. Prüfe, ob es dort schreiben darf."),
            _ => NoGame(),
        };
    }

    private static string OwnFile(string kind) => kind == GameMedia.ScreenshotKind
        ? "Im Ordner liegen eigene Spielbilder. Archieve ersetzt sie nicht, lösche sie dort zuerst."
        : $"Im Ordner liegt ein eigenes {NameOf(kind)}. Archieve ersetzt es nicht, lösche es dort zuerst.";

    private static string UnknownFile(string kind) => kind == GameMedia.ScreenshotKind
        ? "Im Ordner liegen Spielbilder unbekannter Herkunft. Erlaube, sie zu ersetzen, oder lösche sie dort."
        : $"Im Ordner liegt ein {NameOf(kind)} unbekannter Herkunft. Erlaube, es zu ersetzen, oder lösche es dort.";

    private static string NameOf(string kind) => kind switch
    {
        GameMedia.CoverKind => "Cover",
        PictureStore.Banner => "Banner",
        _ => "Logo",
    };

    private static Task<Game?> FindAsync(Guid id, ArchieveDb db, CancellationToken ct) =>
        db.Games.AsNoTracking().SingleOrDefaultAsync(g => g.Id == id && !g.IsMissing, ct);

    private static IResult NoGame() => Problems.NotFound("Dieses Spiel gibt es nicht mehr.");
}
