using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;

namespace Archieve.Server.Api;

/// <summary>
/// Ids of offers, see <see cref="PictureOffer"/>. Missing leaves a kind as it is, an empty list lets Archieve choose
/// again.
/// </summary>
public record PicturePicks(
    List<string>? Cover = null, List<string>? Banner = null, List<string>? Logo = null, List<string>? Screenshots = null);

/// <summary>Pictures that an admin chooses one by one, see <see cref="MatchEndpoints"/>.</summary>
public static class PictureEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var admin = api.MapGroup("/games/{id:guid}/pictures").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapGet("/offers/{offerId}", Preview);
    }

    public static string PreviewAddress(Guid game, string offer) => $"/api/games/{game}/pictures/offers/{offer}";

    private static async Task<IResult> Preview(
        Guid id, string offerId, HttpContext http, PictureOffers offers, CancellationToken ct)
    {
        if (offers.Find(id, offerId) is not { } offer || await offers.LoadAsync(offer, offer.Preview, ct) is not { } picture)
            return Problems.NotFound("Dieses Bild gibt es nicht.");
        http.Response.Headers.CacheControl = "private, max-age=86400";
        return Results.Bytes(picture, PictureStore.TypeOf(picture));
    }

    // The kinds that are named, in the order of GameMedia.Kinds.
    private static List<(string Kind, List<string> Ids)> Named(PicturePicks? picks) =>
        [.. GameMedia.Kinds.Zip([picks?.Cover, picks?.Banner, picks?.Logo, picks?.Screenshots])
            .Where(w => w.Second is not null).Select(w => (w.First, w.Second!))];

    /// <summary>What is wrong about a choice by its form alone, or null.</summary>
    internal static IResult? Check(PicturePicks? picks, List<string> replace)
    {
        if (replace.Any(k => !GameMedia.Kinds.Contains(k)))
            return Problems.Invalid("Möglich sind die Arten cover, banner, logo und screenshots.");
        foreach (var (kind, ids) in Named(picks))
        {
            if (kind == GameMedia.ScreenshotKind && (ids.Count > GameMedia.MaxScreenshots || ids.Distinct().Count() < ids.Count))
                return Problems.Invalid($"Wähle 1 bis {GameMedia.MaxScreenshots} verschiedene Spielbilder.");
            if (kind != GameMedia.ScreenshotKind && ids.Count > 1)
                return Problems.Invalid("Wähle für Cover, Banner und Logo jeweils genau ein Bild.");
        }
        return null;
    }

    /// <summary>Loads all chosen pictures, so that one that fails changes nothing.</summary>
    /// <param name="links">The entries the game has after the change.</param>
    internal static async Task<(Dictionary<string, List<ChosenPicture>> Chosen, IResult? Problem)> LoadAsync(
        Game game, List<GameLink> links, PicturePicks? picks, PictureOffers offers, CancellationToken ct)
    {
        var wanted = Named(picks);
        var sources = links.Select(l => l.Source).ToList();
        var chosen = new Dictionary<string, List<ChosenPicture>>();
        bool IsChoosable(string? id) => id is not null && PictureOffers.IsChoosable(id, sources);

        // A restart forgets what was listed.
        if (wanted.SelectMany(w => w.Ids).Any(i => IsChoosable(i) && offers.Find(game.Id, i) is null))
            await offers.ListAsync(game, links, ct);
        var found = new List<(string Kind, List<PictureOffer> Offers)>();
        foreach (var (kind, ids) in wanted)
        {
            var known = ids.Select(i => IsChoosable(i) ? offers.Find(game.Id, i) : null).ToList();
            if (known.Any(o => o?.Kind != kind))
                return (chosen, NotOffered());
            found.Add((kind, [.. known.OfType<PictureOffer>()]));
        }

        foreach (var (kind, list) in found)
        {
            var pictures = chosen[kind] = [];
            foreach (var offer in list)
            {
                if (await offers.LoadAsync(offer, offer.Full, ct) is not { } content)
                {
                    return (chosen, Problems.Conflict($"Ein Bild von {offer.Shop} lässt sich gerade nicht laden. "
                        + "Es wurde nichts geändert. Wähle ein anderes oder versuche es später noch einmal."));
                }
                pictures.Add(new(offer.Id, content));
            }
        }
        return (chosen, null);
    }

    internal static IResult NotOffered() =>
        Problems.Invalid("Dieses Bild wird nicht angeboten. Lade die Auswahl neu und wähle noch einmal.");

    internal static IResult OwnFile(string kind) => Problems.Invalid(kind == GameMedia.ScreenshotKind
        ? "Im Ordner liegen eigene Spielbilder. Archieve ersetzt sie nicht, lösche sie dort zuerst."
        : $"Im Ordner liegt ein eigenes {NameOf(kind)}. Archieve ersetzt es nicht, lösche es dort zuerst.");

    internal static IResult UnknownFile(string kind) => Problems.Invalid(kind == GameMedia.ScreenshotKind
        ? "Im Ordner liegen Spielbilder unbekannter Herkunft. Erlaube, sie zu ersetzen, oder lösche sie dort."
        : $"Im Ordner liegt ein {NameOf(kind)} unbekannter Herkunft. Erlaube, es zu ersetzen, oder lösche es dort.");

    internal static IResult Stuck() => Problems.Conflict(
        "Archieve kann die alten Bilder im Spielordner nicht ersetzen. Prüfe, ob es dort schreiben darf.");

    private static string NameOf(string kind) => kind switch
    {
        GameMedia.CoverKind => "Cover",
        PictureStore.Banner => "Banner",
        _ => "Logo",
    };
}
