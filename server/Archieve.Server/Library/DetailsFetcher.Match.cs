using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>One run over the games that lack a cover.</summary>
public class CoverRun(List<ICoverSource> sources)
{
    public List<ICoverSource> Sources => sources;

    /// <summary>Cover sources that did not answer. They are left alone for the rest of the run.</summary>
    public List<string> Silent { get; } = [];

    /// <summary>Websites without which some game could not be looked up.</summary>
    public HashSet<string> Unmatched { get; } = [];

    public bool KeyRefused { get; set; }
}

public enum Choosing { Done, NoGame, NoEntry, NotOffered, OwnFile, UnknownFile, Stuck }

// Which entry online a game is, and what follows when that changes.
public partial class DetailsFetcher
{
    // How often a website has to fail before a guess is made without it. Never without Steam.
    private const int GivenUp = 3;

    // Guessed games that wait to be looked up again. Only in memory: they stay "unsure" until something is decided,
    // so a restart at worst drops that second look, and saving the access starts it once more.
    private readonly HashSet<Guid> _reopened = [];

    /// <summary>
    /// Has the guessed games looked up again in the background. Each keeps its guess unless something is proven.
    /// </summary>
    public async Task ReopenUnsureAsync()
    {
        await _lock.WaitAsync();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var unsure = await db.Games.Where(g => !g.IsMissing && g.MatchState == "unsure").Select(g => g.Id).ToListAsync();
            _reopened.UnionWith(unsure);
            _triedInBackground.ExceptWith(unsure);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Takes what is left of Wikipedia out of all games, see <see cref="OldWikipedia"/>. Does nothing the second time.
    /// </summary>
    public async Task RemoveWikipediaAsync(CancellationToken ct = default)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        // The further entries are JSON, so the database cannot pick the games.
        var affected = (await db.Games.AsNoTracking().ToListAsync(ct)).Where(OldWikipedia.IsIn).Select(g => g.Id).ToList();
        foreach (var id in affected)
        {
            // One by one, so that pages do not wait for all of them.
            await _lock.WaitAsync(ct);
            try
            {
                if (await db.Games.FindAsync([id], ct) is not { } game)
                    continue;
                // Also if the folder is gone for the moment.
                await media.UpdateAsync(db, game, () =>
                {
                    OldWikipedia.Remove(game);
                    return Task.CompletedTask;
                }, ct);
            }
            finally
            {
                _lock.Release();
            }
        }
    }

    public static List<ICoverSource> CoverSourcesOf(AsyncServiceScope scope) =>
        [.. scope.ServiceProvider.GetServices<ICoverSource>().Where(s => s.IsConfigured)];

    /// <summary>Looks up which game it is, if that is open, and then its cover.</summary>
    public async Task CoverAsync(Guid id, CoverRun run, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
                return;
            await media.UpdateAsync(db, game, ct: ct);
            run.Unmatched.UnionWith(await MatchAsync(db, game, ct));
            if (game.MatchState is null)
                return;
            if (game.MatchState == "none")
                await LoadAsync(scope, db, game, ct);
            else
                await FindCoverAsync(scope, db, game, run, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Gives a game the entries and pictures an admin chose, in one go, and loads what changes with them.
    /// </summary>
    /// <param name="mode">"entry", "entries", "pictures", "none" or "auto".</param>
    /// <param name="texts">The leading one first, empty for "pictures", "none" and "auto".</param>
    /// <param name="pictures">Empty if they follow the texts.</param>
    /// <param name="picks">Pictures by kind, loaded already. An empty list of a kind ends its choice.</param>
    /// <param name="replace">Kinds whose files of unknown origin a pick may replace.</param>
    /// <returns>
    /// Unless done, what stood in the way and for which kind of picture. Then nothing was chosen.
    /// </returns>
    public async Task<(Choosing Result, string Kind)> ChooseAsync(
        Guid id, string mode, List<string> texts, List<string> pictures, bool replacePictures,
        Dictionary<string, List<ChosenPicture>> picks, List<string> replace)
    {
        var ct = CancellationToken.None;
        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
                return (Choosing.NoGame, "");
            // An admin decides now, also if only about the pictures.
            _reopened.Remove(id);
            await media.UpdateAsync(db, game, ct: ct);
            var keepsEntries = mode == "pictures";
            // A change in "game.nfo" that still waits must not take away what is chosen now.
            if (keepsEntries)
                await MatchAsync(db, game, ct);

            var before = game.TextLinks().Concat(game.PictureEntries).Select(l => l.Source).Distinct().ToList();
            List<string> after = keepsEntries ? before : [.. texts.Concat(pictures).Distinct()];
            if (picks.Values.SelectMany(p => p).Any(p => !PictureOffers.IsChoosable(p.Id, after)))
                return (Choosing.NotOffered, "");

            // Another game also ends what was chosen picture by picture.
            var dropPicks = mode is "auto" or "none" || mode == "entry" && texts[0] != game.DetailsSource;
            if (pictures.SequenceEqual(texts))
                pictures = [];
            var isChosen = texts.Count > 0;
            bool newTexts = false, newPictures = false;
            var links = game.TextLinks().Concat(game.PictureEntries).DistinctBy(l => l.Source).ToDictionary(l => l.Source);
            if (!keepsEntries)
            {
                newTexts = !isChosen || game.ReloadRequested || !texts.SequenceEqual(game.TextLinks().Select(l => l.Source));
                newPictures = !isChosen || replacePictures || game.PicturesReloadRequested || dropPicks && game.Picks.Count > 0
                    || game.ReloadRequested && game.PictureEntries.Count == 0
                    || !(pictures.Count > 0 ? pictures : texts).SequenceEqual(game.PictureLinks().Select(l => l.Source));

                foreach (var source in after)
                {
                    var isNew = !links.ContainsKey(source);
                    // So that what is loaded now is asked again.
                    if (isNew || newPictures)
                        matcher.Forget(source);
                    if (!isNew)
                        continue;
                    var (found, failed) = await matcher.ByIdAsync(game, source, ct);
                    // Without an answer the choice counts anyway.
                    if (found is null && failed.Count == 0)
                        return (Choosing.NoEntry, "");
                    links[source] = new(source, found?.Names.FirstOrDefault(), found?.Address ?? GameMatcher.AddressOf(source));
                }
            }

            // The pictures first: what is chosen then is left alone below, so nothing else is loaded in its place.
            List<string> removed = mode == "entries" ? [.. before.Except(after)] : [];
            var (result, kind, ended) = await ChangePicksAsync(db, game, picks, replace, removed, ct);
            if (result != Choosing.Done)
                return (result, kind);

            if (!keepsEntries)
            {
                if (newTexts)
                    await ForgetTextsAsync(db, game, ct);
                if (newPictures)
                    await ForgetPicturesAsync(db, game, dropPicks, ct);
                await media.UpdateAsync(db, game, () =>
                {
                    var first = isChosen ? links[texts[0]] : null;
                    (game.DetailsSource, game.MatchName, game.MatchAddress) = (first?.Source, first?.Name, first?.Address);
                    game.MoreTexts = [.. texts.Skip(1).Select(s => links[s])];
                    game.PictureEntries = [.. pictures.Select(s => links[s])];
                    game.MatchState = isChosen ? "manual" : mode == "none" ? "none" : null;
                    (game.ReloadRequested, game.PicturesReloadRequested) = (false, false);
                    if (newPictures)
                    {
                        game.ReplacePictures = replacePictures && mode != "none";
                        // The consent is for the pictures that are there now, however long the new ones take.
                        if (game.ReplacePictures)
                            media.AdoptPictures(game);
                    }
                    return Task.CompletedTask;
                }, ct);
            }
            // The same entries again only confirm them.
            if (!newTexts && !newPictures && !ended)
                return (Choosing.Done, "");
            await MatchAsync(db, game, ct);
            if (game.MatchState is not null)
                await LoadAsync(scope, db, game, ct);
            return (Choosing.Done, "");
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Takes away the texts and details that Archieve found for the entries of a game. What the user made stays.
    /// </summary>
    private async Task ForgetTextsAsync(ArchieveDb db, Game game, CancellationToken ct)
    {
        var id = game.Id;
        _revisions[id] = _revisions.GetValueOrDefault(id) + 1;
        _answers.Remove(id);
        _incomplete.Remove(id);
        _lookedUp.Remove(id);
        _triedByWriter.Remove(id);
        _triedInBackground.Remove(id);
        schedule.Forget(id);

        await media.UpdateAsync(db, game, () =>
        {
            // A text from an early version may have been edited by hand, see ApplyTexts.
            if (game is not { TextsCheckedAt: null, DescriptionBy: null, DescriptionSources: null })
                (game.Description, game.DescriptionEn) = (null, null);
            (game.DescriptionBy, game.DescriptionSources, game.WritingRequested) = (null, null, false);

            if (game.FoundGenre is null || game.Genre == game.FoundGenre)
                game.Genre = null;
            if (game.FoundDeveloper is null || game.Developer == game.FoundDeveloper)
                game.Developer = null;
            if (LibraryScanner.YearInName(game.Folder) is null && (game.FoundYear is null || game.Year == game.FoundYear))
                game.Year = null;
            (game.FoundGenre, game.FoundDeveloper, game.FoundYear) = (null, null, null);
            (game.DetailsCheckedAt, game.TextsCheckedAt, game.WriterCheckedAt) = (null, null, null);
            return Task.CompletedTask;
        }, ct);
    }

    /// <summary>
    /// Takes away the pictures that Archieve wrote itself and that nobody changed. What the user made stays, and so
    /// does what an admin chose, unless <paramref name="dropPicks"/>.
    /// </summary>
    private async Task ForgetPicturesAsync(ArchieveDb db, Game game, bool dropPicks, CancellationToken ct)
    {
        _triedInBackground.Remove(game.Id);
        await media.UpdateAsync(db, game, () =>
        {
            if (dropPicks)
                game.Picks = [];
            foreach (var kind in GameMedia.Kinds.Where(k => !game.IsPicked(k)))
                Forget(game, kind);
            (game.ArtCheckedAt, game.CoverCheckedAt) = (null, null);
            return Task.CompletedTask;
        }, ct);
        // Takes what is left in the folder.
        await media.UpdateAsync(db, game, ct: ct);
    }

    private static void CheckAgain(Game game) =>
        (game.DetailsCheckedAt, game.TextsCheckedAt, game.WriterCheckedAt, game.ArtCheckedAt, game.CoverCheckedAt) =
            (null, null, null, null, null);

    /// <summary>
    /// Decides which entry a game is, if that is open, and applies a change made in "game.nfo". The caller saves.
    /// </summary>
    /// <returns>Websites that did not answer, if the game is still open because of that.</returns>
    private async Task<List<string>> MatchAsync(ArchieveDb db, Game game, CancellationToken ct)
    {
        if (game.ReloadRequested || game.PicturesReloadRequested)
        {
            var pictures = game.PicturesReloadRequested || game.PictureEntries.Count == 0;
            if (game.ReloadRequested)
                await ForgetTextsAsync(db, game, ct);
            if (pictures)
                await ForgetPicturesAsync(db, game, dropPicks: false, ct);
            await media.UpdateAsync(db, game, () =>
            {
                (game.ReloadRequested, game.PicturesReloadRequested) = (false, false);
                return Task.CompletedTask;
            }, ct);
            return [];
        }
        if (!(game.MatchState == "unsure" && _reopened.Contains(game.Id)))
        {
            // Decided meanwhile, by an admin or in "game.nfo".
            _reopened.Remove(game.Id);
            if (game.MatchState is not null)
                return [];
        }

        var current = game.DetailsSource;
        Candidate? present = null;
        if (current is not null)
        {
            // From before there were states, or the folder was renamed.
            (present, var missing) = await matcher.ByIdAsync(game, current, ct);
            // Not for a guess: it may fit and still be one of several games that do.
            if (present?.Fits == true && !_reopened.Contains(game.Id))
            {
                await SetAsync(db, game, "sure", current, present, ct);
                return [];
            }
            // Wikidata may stay broken, then the shop's word has to do.
            if (missing.Any(n => n != GameMatcher.WikidataName || pauses.Failures(n) < GivenUp))
                return missing;
        }

        // A year that only the guess itself brought proves nothing about it.
        var judged = _reopened.Contains(game.Id) && game.Year == game.FoundYear && LibraryScanner.YearInName(game.Folder) is null
            ? new Game { Title = game.Title, Edition = game.Edition, Folder = game.Folder }
            : game;
        var result = await matcher.DecideAsync(judged, ct);
        if (!IsSettled(result))
            return result.Failed;
        _reopened.Remove(game.Id);
        var choice = result.Choice;
        var state = result.Sure ? "sure" : "unsure";
        if (current is not null && choice?.Source != current)
        {
            // Nothing is swapped silently if pictures may be the user's own. Chosen entries for them stay anyway.
            var follows = game.PictureEntries.Count == 0;
            if (!result.Sure || follows && media.UnknownPictures(game) > 0)
            {
                await SetAsync(db, game, "unsure", current, present, ct);
                return [];
            }
            await ForgetTextsAsync(db, game, ct);
            if (follows)
                await ForgetPicturesAsync(db, game, dropPicks: false, ct);
        }
        await SetAsync(db, game, state, choice?.Source, choice, ct, checkAgain: current is null && choice is not null);
        return [];
    }

    private Task SetAsync(
        ArchieveDb db, Game game, string state, string? source, Candidate? entry, CancellationToken ct, bool checkAgain = false) =>
        media.UpdateAsync(db, game, () =>
        {
            // What was not found without an entry may be there with it.
            if (checkAgain)
                CheckAgain(game);
            game.MatchState = state;
            game.DetailsSource = source;
            game.MatchName = entry?.Names.FirstOrDefault();
            game.MatchAddress = entry?.Address ?? GameMatcher.AddressOf(source);
            return Task.CompletedTask;
        }, ct);

    private bool IsSettled(Matching result) =>
        result.IsComplete
        || result is { Sure: true, Choice: { } sure } && !result.Failed.Contains("Steam")
            && (sure.Rank == 0 || !result.Failed.Contains("GOG"))
        || result.Failed.All(name => name != "Steam" && pauses.Failures(name) >= GivenUp);

    private async Task FindCoverAsync(AsyncServiceScope scope, ArchieveDb db, Game game, CoverRun run, CancellationToken ct)
    {
        if (game.CoverCheckedAt is not null || !Wants(game, GameMedia.CoverKind, game.CoverSource))
            return;
        Cover? cover = null;
        await foreach (var (entry, source) in InOrderAsync(game, run.Sources, ct))
        {
            try
            {
                if (PictureOnly(await source.FindAsync(entry, ct)) is { } found)
                {
                    cover = found;
                    break;
                }
            }
            catch (Exception e) when (e is HttpRequestException or JsonException
                || (e is TaskCanceledException && !ct.IsCancellationRequested))
            {
                logger.LogWarning(e, "{Source} did not answer properly.", source.Name);
                run.Sources.Remove(source);
                if (source is SteamGridDb
                    && e is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden })
                    run.KeyRefused = true;
                else
                    run.Silent.Add(source.Name);
            }
        }

        await media.UpdateAsync(db, game, async () =>
        {
            if (game.ReloadRequested || game.PicturesReloadRequested)
                return;
            if (cover is not null && !game.IsPicked(GameMedia.CoverKind)
                && MakeRoom(game, GameMedia.CoverKind, game.CoverSource)
                && await store.SaveAsync(game.Id, cover.Content))
                game.CoverSource = cover.Source;
            // A game that not every source was asked about stays open for the next run.
            // Nor one whose entry nobody can be asked about while IGDB is not set up.
            var unasked = game.PictureLinks().Any(l => l.Source.StartsWith("igdb:", StringComparison.Ordinal))
                && !run.Sources.Any(s => s is Igdb);
            if (cover is not null || !unasked && run is { Silent.Count: 0, KeyRefused: false })
                game.CoverCheckedAt = time.GetUtcNow().UtcDateTime;
        }, ct);
    }

    // SteamGridDB is asked about all entries before any shop is, the shops then entry by entry.
    // Lazy, as what an entry is asked for may need a request. A source taken out of the list is not asked again.
    private async IAsyncEnumerable<(Entry Entry, T Source)> InOrderAsync<T>(
        Game game, List<T> sources, [EnumeratorCancellation] CancellationToken ct)
    {
        var links = game.PictureLinks().DefaultIfEmpty().ToList();
        var entries = new Entry?[links.Count];
        var all = sources.ToList();
        foreach (var group in new[] { all.Where(s => s is SteamGridDb), all.Where(s => s is not SteamGridDb) })
            for (var i = 0; i < links.Count; i++)
                foreach (var source in group)
                    if (sources.Contains(source))
                        yield return (entries[i] ??= await AskedForAsync(game, links[i], ct), source);
    }

    // A source may answer with something else, the next one is asked then.
    private static Cover? PictureOnly(Cover? found) =>
        found is not null && PictureStore.TypeOf(found.Content) is not null ? found : null;

    // What the sources of pictures are asked for. Without an entry, they search by the title alone.
    private async Task<Entry> AskedForAsync(Game game, GameLink? link, CancellationToken ct) =>
        link is null || link.Source == game.DetailsSource
            ? Entry.Of(game)
            : new(game.Title, link.Source,
                link.Name ?? (await matcher.EntryAsync(game, link.Source, null, ct)).Entry.Names.FirstOrDefault());
}
