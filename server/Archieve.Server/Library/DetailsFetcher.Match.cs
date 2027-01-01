using System.Net;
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

public enum Choosing { Done, NoGame, NoEntry }

// Which entry online a game is, and what follows when that changes.
public partial class DetailsFetcher
{
    // How often a website has to fail before a guess is made without it. Never without Steam.
    private const int GivenUp = 3;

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

    /// <summary>Gives a game the entry an admin chose, and loads everything for it.</summary>
    /// <param name="mode">"entry", "none" or "auto".</param>
    public async Task<Choosing> ChooseAsync(Guid id, string mode, string? source, bool replacePictures)
    {
        var ct = CancellationToken.None;
        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
                return Choosing.NoGame;
            await media.UpdateAsync(db, game, ct: ct);

            // The same entry again only confirms it.
            if (mode == "entry" && source == game.DetailsSource && !replacePictures && !game.ReloadRequested)
            {
                await media.UpdateAsync(db, game, () =>
                {
                    game.MatchState = "manual";
                    return Task.CompletedTask;
                }, ct);
                return Choosing.Done;
            }

            Candidate? chosen = null;
            if (mode == "entry")
            {
                matcher.Forget(source!);
                (chosen, var failed) = await matcher.ByIdAsync(game, source!, ct);
                // Without an answer the choice counts anyway.
                if (chosen is null && failed.Count == 0)
                    return Choosing.NoEntry;
            }

            await ForgetAsync(db, game, ct);
            await media.UpdateAsync(db, game, () =>
            {
                game.DetailsSource = mode == "entry" ? source : null;
                game.MatchState = mode switch { "entry" => "manual", "none" => "none", _ => null };
                game.MatchName = chosen?.Names.FirstOrDefault();
                game.MatchAddress = chosen?.Address ?? GameMatcher.AddressOf(game.DetailsSource);
                game.ReplacePictures = replacePictures && mode != "none";
                game.ReloadRequested = false;
                // The consent is for the pictures that are there now, however long the new ones take.
                if (game.ReplacePictures)
                    media.AdoptPictures(game);
                return Task.CompletedTask;
            }, ct);
            await MatchAsync(db, game, ct);
            if (game.MatchState is not null)
                await LoadAsync(scope, db, game, ct);
            return Choosing.Done;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Takes away what Archieve loaded for the entry of a game: found texts and details, and the pictures it wrote
    /// itself and that nobody changed. What the user made stays.
    /// </summary>
    private async Task ForgetAsync(ArchieveDb db, Game game, CancellationToken ct)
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

            media.RemovePictures(game, kind: null);
            store.Delete(id);
            (game.CoverSource, game.BannerSource, game.LogoSource, game.PicturesSource) = (null, null, null, null);
            game.PictureCount = 0;
            CheckAgain(game);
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
        if (game.ReloadRequested)
        {
            await ForgetAsync(db, game, ct);
            await media.UpdateAsync(db, game, () =>
            {
                game.ReloadRequested = false;
                return Task.CompletedTask;
            }, ct);
            return [];
        }
        if (game.MatchState is not null)
            return [];

        var current = game.DetailsSource;
        Candidate? present = null;
        if (current is not null)
        {
            // From before there were states, or the folder was renamed.
            (present, var missing) = await matcher.ByIdAsync(game, current, ct);
            if (present?.Fits == true)
            {
                await SetAsync(db, game, "sure", current, present, ct);
                return [];
            }
            // Wikidata may stay broken, then the shop's word has to do.
            if (missing.Any(n => n != "Wikipedia" || pauses.Failures(n) < GivenUp))
                return missing;
        }

        var result = await matcher.DecideAsync(game, ct);
        if (!IsSettled(result))
            return result.Failed;
        var choice = result.Choice;
        var state = result.Sure ? "sure" : "unsure";
        if (current is not null && choice?.Source != current)
        {
            // Nothing is swapped silently if pictures may be the user's own.
            if (!result.Sure || media.UnknownPictures(game) > 0)
            {
                await SetAsync(db, game, "unsure", current, present, ct);
                return [];
            }
            await ForgetAsync(db, game, ct);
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
        if (game.CoverCheckedAt is not null || !Wants(game, game.CoverSource))
            return;
        var entry = Entry.Of(game);
        Cover? cover = null;
        foreach (var source in run.Sources.ToList())
        {
            try
            {
                if (await source.FindAsync(entry, ct) is { } found && PictureStore.TypeOf(found.Content) is not null)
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
            if (game.ReloadRequested)
                return;
            if (cover is not null && MakeRoom(game, GameMedia.CoverKind, game.CoverSource)
                && await store.SaveAsync(game.Id, cover.Content))
                game.CoverSource = cover.Source;
            // A game that not every source was asked about stays open for the next run.
            if (cover is not null || run is { Silent.Count: 0, KeyRefused: false })
                game.CoverCheckedAt = time.GetUtcNow().UtcDateTime;
        }, ct);
    }
}
