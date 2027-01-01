using Archieve.Server.Data;

namespace Archieve.Server.Library;

public enum PickError { NoGame, OwnFile, UnknownFile, Stuck }

/// <summary>A picture an admin chose, loaded already.</summary>
public record ChosenPicture(string Id, byte[] Content);

// Pictures that an admin chose one by one, and the texts of an entry for a look before choosing it.
public partial class DetailsFetcher
{
    /// <summary>
    /// Gives a game the pictures an admin chose. An empty list of a kind ends the choice, then Archieve looks again.
    /// </summary>
    /// <param name="replace">Kinds whose files of unknown origin may be replaced.</param>
    /// <returns>Null if done, otherwise what stood in the way and for which kind. Then nothing was chosen.</returns>
    public async Task<(PickError Error, string Kind)?> PickAsync(
        Guid id, Dictionary<string, List<ChosenPicture>> chosen, List<string> replace)
    {
        var ct = CancellationToken.None;
        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
                return (PickError.NoGame, "");
            await media.UpdateAsync(db, game, ct: ct);
            // A change in "game.nfo" that still waits must not take away what is chosen now.
            await MatchAsync(db, game, ct);

            var picked = chosen.Where(c => c.Value.Count > 0).ToList();
            foreach (var (kind, _) in picked)
            {
                var state = media.StateOf(game, kind);
                if (state == PictureState.Own)
                    return (PickError.OwnFile, kind);
                if (state == PictureState.Unknown && !replace.Contains(kind))
                    return (PickError.UnknownFile, kind);
            }
            var ended = chosen.Where(c => c.Value.Count == 0 && game.IsPicked(c.Key)).Select(c => c.Key).ToList();

            string? stuck = null;
            await media.UpdateAsync(db, game, async () =>
            {
                foreach (var (kind, _) in picked)
                {
                    if (replace.Contains(kind))
                        media.AdoptPictures(game, kind);
                    media.RemovePictures(game, kind);
                    // A file that stays would count more than the choice.
                    if (media.HasPictures(game, kind))
                        stuck = kind;
                }
                if (stuck is not null)
                    return;
                foreach (var kind in ended)
                {
                    game.Picks = [.. game.Picks.Where(p => p.Kind != kind)];
                    Forget(game, kind);
                    if (kind == GameMedia.CoverKind)
                        game.CoverCheckedAt = null;
                    else
                        game.ArtCheckedAt = null;
                }
                foreach (var (kind, pictures) in picked)
                    await KeepAsync(game, kind, pictures);
            }, ct);
            if (stuck is not null)
                return (PickError.Stuck, stuck);

            // Writes the files, now that the old ones are gone.
            await media.UpdateAsync(db, game, ct: ct);
            if (ended.Count > 0 && game.MatchState is not null)
                await LoadAsync(scope, db, game, ct);
            return null;
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task KeepAsync(Game game, string kind, List<ChosenPicture> pictures)
    {
        for (var i = 0; i < pictures.Count; i++)
        {
            await store.SaveAsync(game.Id, pictures[i].Content, kind switch
            {
                GameMedia.CoverKind => null,
                GameMedia.ScreenshotKind => $"{i}",
                _ => kind,
            });
        }
        // The ids change with the choice, and so do the addresses of the pictures.
        var source = string.Join(' ', pictures.Select(p => p.Id));
        switch (kind)
        {
            case GameMedia.CoverKind:
                game.CoverSource = source;
                break;
            case PictureStore.Banner:
                game.BannerSource = source;
                break;
            case PictureStore.Logo:
                game.LogoSource = source;
                break;
            default:
                (game.PicturesSource, game.PictureCount, game.SmallPictures) = (source, pictures.Count, false);
                break;
        }
        game.Picks = [.. game.Picks.Where(p => p.Kind != kind), .. pictures.Select(p => new PicturePick(kind, p.Id))];
    }

    // Takes away the pictures of a kind that Archieve wrote and nobody changed.
    private void Forget(Game game, string kind)
    {
        media.RemovePictures(game, kind);
        switch (kind)
        {
            case GameMedia.CoverKind:
                store.Delete(game.Id, null);
                game.CoverSource = null;
                break;
            case PictureStore.Banner:
                store.Delete(game.Id, kind);
                game.BannerSource = null;
                break;
            case PictureStore.Logo:
                store.Delete(game.Id, kind);
                game.LogoSource = null;
                break;
            default:
                for (var i = 0; i < GameMedia.MaxScreenshots; i++)
                    store.Delete(game.Id, $"{i}");
                (game.PicturesSource, game.PictureCount, game.SmallPictures) = (null, 0, false);
                break;
        }
    }

    /// <summary>The texts of one entry alone, which need not belong to the game. Nothing is stored.</summary>
    /// <returns>Failed names the websites that did not answer.</returns>
    public async Task<(List<SourceText> Texts, List<string> Failed)> TextsOfAsync(Game game, Candidate entry, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var texts = new List<SourceText>();
        var failed = new List<string>();
        var shop = scope.ServiceProvider.GetServices<IDetailsSource>().FirstOrDefault(s => s.Name == entry.Shop);
        var name = shop?.Name ?? WikipediaName;
        var (_, answered) = await pauses.AskAsync<object>(shop is null ? name : name + TextOnly, async () =>
        {
            if (shop is not null)
                texts.AddRange((await shop.FindDetailsAsync(game, entry, ct))?.Texts ?? []);
            else if (entry.Entity is { } article)
                texts.AddRange(await scope.ServiceProvider.GetRequiredService<Wikipedia>().ArticlesAsync(article, ct));
            return null;
        }, ct);
        if (!answered)
            failed.Add(name);
        return (texts, failed);
    }
}
