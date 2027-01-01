using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>A picture an admin chose, loaded already.</summary>
public record ChosenPicture(string Id, byte[] Content);

// Pictures that an admin chose one by one, and the texts of an entry for a look before choosing it.
public partial class DetailsFetcher
{
    /// <summary>
    /// Takes over the pictures an admin chose, and ends the choices of entries that the game loses. The caller holds
    /// the lock.
    /// </summary>
    /// <param name="removed">Entries that the game is about to lose.</param>
    /// <returns>Ended: a choice ended, so that Archieve has to look for a picture again.</returns>
    private async Task<(Choosing Result, string Kind, bool Ended)> ChangePicksAsync(
        ArchieveDb db, Game game, Dictionary<string, List<ChosenPicture>> chosen, List<string> replace, List<string> removed,
        CancellationToken ct)
    {
        var picked = chosen.Where(c => c.Value.Count > 0).ToDictionary();
        foreach (var kind in picked.Keys)
        {
            var state = media.StateOf(game, kind);
            if (state == PictureState.Own)
                return (Choosing.OwnFile, kind, false);
            if (state == PictureState.Unknown && !replace.Contains(kind))
                return (Choosing.UnknownFile, kind, false);
        }
        var ended = chosen.Where(c => c.Value.Count == 0 && game.IsPicked(c.Key)).Select(c => c.Key).ToList();
        foreach (var kind in GameMedia.Kinds.Where(k => !chosen.ContainsKey(k)))
        {
            var all = game.Picks.Where(p => p.Kind == kind).ToList();
            var rest = all.Where(p => !PictureOffers.IsFrom(p.Id, removed)).ToList();
            if (rest.Count == all.Count)
                continue;
            // The other screenshots stay, if the stored ones still are the chosen ones.
            if (kind == GameMedia.ScreenshotKind && rest.Count > 0 && await StoredScreenshotsAsync(game, all, rest) is { } kept)
                picked[kind] = kept;
            else
                ended.Add(kind);
        }
        if (picked.Count == 0 && ended.Count == 0)
            return (Choosing.Done, "", false);

        string? stuck = null;
        await media.UpdateAsync(db, game, async () =>
        {
            var written = game.WrittenPictures;
            foreach (var kind in picked.Keys)
            {
                if (replace.Contains(kind))
                    media.AdoptPictures(game, kind);
                media.RemovePictures(game, kind);
                // A file that stays would count more than the choice.
                if (media.HasPictures(game, kind))
                    stuck = kind;
            }
            if (stuck is not null)
            {
                game.WrittenPictures = written;
                return;
            }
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
            return (Choosing.Stuck, stuck, false);

        // Writes the files, now that the old ones are gone.
        await media.UpdateAsync(db, game, ct: ct);
        return (Choosing.Done, "", ended.Count > 0);
    }

    // The contents of the screenshots to keep, or null if what is stored is not what was chosen.
    private async Task<List<ChosenPicture>?> StoredScreenshotsAsync(Game game, List<PicturePick> all, List<PicturePick> keep)
    {
        if (game.PictureCount != all.Count || media.StateOf(game, GameMedia.ScreenshotKind) != PictureState.Free)
            return null;
        var kept = new List<ChosenPicture>();
        foreach (var pick in keep)
        {
            if (store.Open(game.Id, $"{all.IndexOf(pick)}") is not { } stored)
                return null;
            await using var content = stored.Content;
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy);
            kept.Add(new(pick.Id, copy.ToArray()));
        }
        return kept;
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
