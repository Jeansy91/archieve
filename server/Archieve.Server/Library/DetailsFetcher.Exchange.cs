using Archieve.Server.Data;

namespace Archieve.Server.Library;

// The one exchange of the pictures from before SteamGridDB came first.
public partial class DetailsFetcher
{
    private static readonly string[] ExchangedKinds = [GameMedia.CoverKind, PictureStore.Banner, PictureStore.Logo];

    /// <summary>
    /// Puts the cover, banner and logo of SteamGridDB in place of those the game has, once, see
    /// <see cref="Game.AwaitsGridPictures"/>. Where SteamGridDB has none, the old one stays.
    /// </summary>
    private async Task ExchangeForGridPicturesAsync(AsyncServiceScope scope, ArchieveDb db, Game game, CancellationToken ct)
    {
        var grid = scope.ServiceProvider.GetRequiredService<SteamGridDb>();
        if (!game.AwaitsGridPictures || !grid.IsConfigured || game.MatchState is null or "none"
            || game.ReloadRequested || game.PicturesReloadRequested)
            return;

        var wanted = ExchangedKinds.Where(kind => IsExchangeable(game, kind)).ToList();
        var found = new Dictionary<string, Cover>();
        var answered = true;
        if (wanted.Count > 0)
        {
            await foreach (var (entry, source) in InOrderAsync(game, new List<SteamGridDb> { grid }, ct))
            {
                (_, answered) = await pauses.AskAsync<object>(source.Name + ArtOnly, async () =>
                {
                    foreach (var kind in wanted.Where(k => !found.ContainsKey(k)))
                    {
                        var picture = await (kind switch
                        {
                            GameMedia.CoverKind => source.FindAsync(entry, ct),
                            PictureStore.Banner => source.FindBannerAsync(entry, ct),
                            _ => source.FindLogoAsync(entry, ct),
                        });
                        if (picture is not null && PictureStore.IsUsable(picture.Content))
                            found[kind] = picture;
                    }
                    return null;
                }, ct);
                if (!answered || found.Count == wanted.Count)
                    break;
            }
        }

        // Searching takes a while, so everything is checked again.
        await media.UpdateAsync(db, game, async () =>
        {
            if (game.ReloadRequested || game.PicturesReloadRequested)
                return;
            foreach (var (kind, picture) in found)
                if (IsExchangeable(game, kind))
                    await ExchangePictureAsync(game, kind, picture);
            // What was not asked about is tried again later.
            if (answered)
                game.AwaitsGridPictures = false;
        }, ct);
        // Writes the new files, now that the old ones are gone.
        await media.UpdateAsync(db, game, ct: ct);
    }

    // A deleted picture stays away, and one chosen by hand or changed in the folder stays. Files of unknown origin stay
    // too: a picture from online that lies in the folder has a record, otherwise the folder's file counts.
    private bool IsExchangeable(Game game, string kind)
    {
        var have = kind switch
        {
            GameMedia.CoverKind => game.CoverSource,
            PictureStore.Banner => game.BannerSource,
            _ => game.LogoSource,
        };
        return have is not null && !have.StartsWith("steamgriddb", StringComparison.Ordinal)
            && !game.IsPicked(kind) && media.MayReplace(game, kind);
    }

    private async Task ExchangePictureAsync(Game game, string kind, Cover picture)
    {
        var name = kind == GameMedia.CoverKind ? null : kind;
        // Stored first, so that nothing is removed before the new picture is there.
        if (!await store.SaveAsync(game.Id, picture.Content, name))
            return;
        var written = game.WrittenPictures;
        media.RemovePictures(game, kind);
        if (media.HasPictures(game, kind))
        {
            // The old file cannot be removed and counts. Without the copy, it is taken from the folder again.
            game.WrittenPictures = written;
            store.Delete(game.Id, name);
            return;
        }
        switch (kind)
        {
            case GameMedia.CoverKind:
                game.CoverSource = picture.Source;
                break;
            case PictureStore.Banner:
                game.BannerSource = picture.Source;
                break;
            default:
                game.LogoSource = picture.Source;
                break;
        }
    }
}
