using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Looks up genre, descriptions and pictures, when somebody opens a game's page for the first time and
/// otherwise slowly in the background, see <see cref="DetailsBackground"/>. Only <see cref="WriterBackground"/>
/// lets the <see cref="IDescriptionWriter"/> write, so that nobody waits for it.
/// </summary>
public partial class DetailsFetcher(
    IServiceScopeFactory scopes, PictureStore store, GameMedia media, GameMatcher matcher, SourcePauses pauses,
    SteamLimit steamLimit, WikimediaLimit wikimediaLimit, WriterSchedule schedule, TimeProvider time, ILogger<DetailsFetcher> logger)
{
    private const string WikipediaName = "Wikipedia";
    private const string TextOnly = " text";
    private const string ArtOnly = " art";
    // After that many failures in a row, or incomplete tries for a game, the writer takes what is there.
    private const int EnoughTries = 3;
    private const int CachedTexts = 50;

    // One game at a time. Two people opening the same page then cause one request, not two.
    private readonly SemaphoreSlim _lock = new(1, 1);
    // Counts the changes of a game's entry, so that a text for an old one is dropped.
    private readonly Dictionary<Guid, int> _revisions = [];
    // So that a game which keeps failing does not hold up the others.
    private readonly HashSet<Guid> _triedInBackground = [];
    private readonly HashSet<Guid> _triedByWriter = [];
    // The rest belongs to the writer and is only touched while holding the lock.
    private readonly HashSet<Guid> _lookedUp = [];
    private readonly Dictionary<Guid, int> _incomplete = [];
    // So that the sources are not asked twice shortly after one another.
    private readonly Dictionary<Guid, (string Title, string? Source, Answers Answers)> _answers = [];
    private readonly SemaphoreSlim _writing = new(1, 1);

    /// <summary>
    /// Looks up the next game that lacks something. Waits while a source of details is paused: otherwise a short
    /// failure of Steam would give many games the second choice for good. Sources that only add texts hold up
    /// nothing but the games that wait for them alone.
    /// </summary>
    /// <returns>False if there is nothing to do right now.</returns>
    public async Task<bool> FetchNextAsync(CancellationToken ct = default)
    {
        await WaitForTurnAsync(ct);
        await _lock.WaitAsync(ct);
        try
        {
            if (pauses.Paused.Any(name => !IsForTextsOnly(name)))
                return false;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var textsPaused = pauses.Paused.Any(IsForTextsOnly);
            var open = await db.Games
                .Where(g => !g.IsMissing && (g.MatchState == null || g.ReloadRequested || g.DetailsCheckedAt == null
                    || g.ArtCheckedAt == null || !textsPaused && g.TextsCheckedAt == null))
                .OrderBy(g => g.Title).Select(g => g.Id).ToListAsync(ct);
            var next = open.Where(id => !_triedInBackground.Contains(id)).Take(1).ToList();
            if (next.Count == 0)
            {
                _triedInBackground.Clear();
                return false;
            }
            _triedInBackground.Add(next[0]);
            await FetchLockedAsync(next[0], ct);
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// For work in the background, before it takes the lock: whoever opens a page meanwhile must not wait for the
    /// background's turn at Steam and Wikimedia.
    /// </summary>
    public async Task WaitForTurnAsync(CancellationToken ct)
    {
        await steamLimit.WaitForBackgroundAsync(ct);
        // A paused Wikipedia is not asked, so there is nothing to wait for.
        if (!pauses.IsPaused(WikipediaName))
            await wikimediaLimit.WaitForBackgroundAsync(ct);
    }

    /// <summary>
    /// Lets the writer write the next game. Requests of admins come first. The lock is not held while it writes,
    /// so pages and other games do not wait for it.
    /// </summary>
    /// <returns>False if there is nothing to do right now.</returns>
    public async Task<bool> WriteNextAsync(CancellationToken ct = default)
    {
        await _writing.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            if (scope.ServiceProvider.GetService<IDescriptionWriter>() is not { IsConfigured: true } writer
                || schedule.PausedUntil is not null)
                return false;

            WriteJob? job;
            await WaitForTurnAsync(ct);
            await _lock.WaitAsync(ct);
            try
            {
                // Waits for sources with a short failure, not for those that keep failing.
                if (pauses.Paused.Any(name => !name.EndsWith(ArtOnly, StringComparison.Ordinal)
                    && pauses.Failures(name) < EnoughTries))
                    return false;
                var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
                var open = await db.Games
                    // Only for games that are surely known.
                    .Where(g => !g.IsMissing && (g.MatchState == "sure" || g.MatchState == "manual")
                        && (g.WritingRequested || g.DescriptionBy == null && g.WriterCheckedAt == null))
                    .OrderByDescending(g => g.WritingRequested).ThenBy(g => g.Title)
                    .Select(g => new { g.Id, g.WritingRequested, HasDetails = g.DetailsCheckedAt != null }).ToListAsync(ct);
                // The details come first, unless they cannot be completed.
                var next = open
                    .Where(g => (g.HasDetails || g.WritingRequested || _lookedUp.Contains(g.Id))
                        && schedule.CanTry(g.Id) && !_triedByWriter.Contains(g.Id))
                    .Select(g => (Guid?)g.Id).FirstOrDefault();
                if (next is null)
                {
                    _triedByWriter.Clear();
                    return false;
                }
                _triedByWriter.Add(next.Value);
                job = await PrepareAsync(next.Value, ct);
            }
            finally
            {
                _lock.Release();
            }
            if (job is not null)
                await WriteAsync(writer, job, ct);
            return true;
        }
        finally
        {
            _writing.Release();
        }
    }

    /// <summary>Lets the writer write this game again. Asking for it confirms a guessed entry.</summary>
    public async Task<WritingRequest> RequestWritingAsync(Guid id)
    {
        await _lock.WaitAsync();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync(id) is not { IsMissing: false } game)
                return WritingRequest.NoGame;
            await media.UpdateAsync(db, game);
            await MatchAsync(db, game, CancellationToken.None);
            if (game.MatchState == "none")
                return WritingRequest.NoEntry;
            // Still not looked up because a website does not answer.
            if (game.MatchState is null)
                return WritingRequest.NotMatched;
            await media.UpdateAsync(db, game, () =>
            {
                if (game.MatchState == "unsure")
                    game.MatchState = "manual";
                (game.WritingRequested, game.WriterCheckedAt) = (true, null);
                return Task.CompletedTask;
            });
            schedule.Forget(id);
            _triedByWriter.Remove(id);
            _incomplete.Remove(id);
            _answers.Remove(id);
            return WritingRequest.Accepted;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task FetchAsync(Guid id)
    {
        await _lock.WaitAsync();
        try
        {
            await FetchLockedAsync(id, CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task FetchLockedAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
            return;
        // Takes over what somebody changed in "game.nfo", which may be the entry.
        await media.UpdateAsync(db, game, ct: ct);
        await MatchAsync(db, game, ct);
        if (game.MatchState is not null)
            await LoadAsync(scope, db, game, ct);
    }

    /// <summary>Loads what is still missing for the entry of a game.</summary>
    private async Task LoadAsync(AsyncServiceScope scope, ArchieveDb db, Game game, CancellationToken ct)
    {
        if (game.MatchState == "none")
        {
            await media.UpdateAsync(db, game, () =>
            {
                var now = time.GetUtcNow().UtcDateTime;
                game.DetailsCheckedAt ??= now;
                game.TextsCheckedAt ??= now;
                game.ArtCheckedAt ??= now;
                game.CoverCheckedAt ??= now;
                game.WriterCheckedAt ??= now;
                return Task.CompletedTask;
            }, ct);
            return;
        }

        var (entry, known) = await matcher.EntryAsync(game, ct);
        var needsDetails = game.DetailsCheckedAt is null;
        var answers = known && (needsDetails || game.TextsCheckedAt is null)
            ? await AskSourcesAsync(scope, game, entry, needsDetails, ct)
            : null;
        var detailsComplete = !needsDetails || answers is { DetailsComplete: true };
        var art = known && detailsComplete && game.ArtCheckedAt is null
            ? await FindArtAsync(scope, game, ct)
            : new Answer<Art>(null, false);

        // Searching takes a while. Whatever changed in the folder meanwhile is taken over first.
        await media.UpdateAsync(db, game, async () =>
        {
            // The entry was just changed by hand, the next run loads it.
            if (game.ReloadRequested)
                return;
            var now = time.GetUtcNow().UtcDateTime;
            if (known && entry.Source != "" && game.MatchName is null && entry.Names.Count > 0)
                (game.MatchName, game.MatchAddress) = (entry.Title, entry.Address);
            if (needsDetails && answers is not null)
                await ApplyAsync(game, entry, answers.Details);
            if (detailsComplete)
                game.DetailsCheckedAt ??= now;
            if (answers is not null)
                ApplyTexts(game, answers, now, decide: answers.TextsComplete);
            if (art.Found?.Banner is { } banner && await SaveArtAsync(game, PictureStore.Banner, game.BannerSource, banner))
                game.BannerSource = banner.Source;
            if (art.Found?.Logo is { } logo && await SaveArtAsync(game, PictureStore.Logo, game.LogoSource, logo))
                game.LogoSource = logo.Source;
            if (art.IsComplete)
                game.ArtCheckedAt = now;
        }, ct);
        if (known)
            await FindCoverAsync(scope, db, game, new CoverRun(CoverSourcesOf(scope)), ct);
        // Writes what could not be written while the replaced files were still there.
        await media.UpdateAsync(db, game, () =>
        {
            if (game is { CoverCheckedAt: not null, ArtCheckedAt: not null, DetailsCheckedAt: not null })
                game.ReplacePictures = false;
            return Task.CompletedTask;
        }, ct);

        _lookedUp.Add(game.Id);
        if (answers is { TextsComplete: true, Texts.Count: > 0 } && game.DescriptionBy is null
            && scope.ServiceProvider.GetService<IDescriptionWriter>() is { IsConfigured: true }
            && (_answers.Count < CachedTexts || _answers.ContainsKey(game.Id)))
            _answers[game.Id] = (game.Title, game.DetailsSource, answers);
    }

    /// <returns>What the writer has to do, if the texts suffice.</returns>
    private async Task<WriteJob?> PrepareAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
            return null;
        await media.UpdateAsync(db, game, ct: ct);
        // Changed by hand just now.
        if (game.ReloadRequested || game.MatchState is not ("sure" or "manual"))
            return null;

        var answers = _answers.Remove(id, out var cached) && cached.Title == game.Title && cached.Source == game.DetailsSource
            ? cached.Answers
            : null;
        if (answers is null)
        {
            var (entry, known) = await matcher.EntryAsync(game, ct);
            answers = known
                ? await AskSourcesAsync(scope, game, entry, needsDetails: false, ct)
                : new(null, false, [], false, [], [entry.Shop]);
        }
        var complete = answers.TextsComplete;
        var enough = complete;
        if (!enough)
        {
            var tries = _incomplete[id] = _incomplete.GetValueOrDefault(id) + 1;
            // The source may stay broken, then what is there has to do.
            enough = tries >= EnoughTries || answers.Failed.All(name => pauses.Failures(name) >= EnoughTries);
        }

        await media.UpdateAsync(db, game, () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            ApplyTexts(game, answers, now, decide: enough);
            // Nothing to write from. With a source missing there may still be something later.
            if (complete && answers.Texts.Count == 0)
                (game.WriterCheckedAt, game.WritingRequested) = (now, false);
            return Task.CompletedTask;
        }, ct);

        if (!enough)
            return null;
        if (answers.Texts.Count == 0)
        {
            if (game.WriterCheckedAt is null)
                schedule.Skip(id);
            return null;
        }
        return new WriteJob(game.Id, game.Title, game.Edition, answers.Texts, game.DetailsSource, _revisions.GetValueOrDefault(id));
    }

    private async Task WriteAsync(IDescriptionWriter writer, WriteJob job, CancellationToken ct)
    {
        var revision = schedule.Revision;
        GameTexts? texts;
        try
        {
            texts = await writer.WriteAsync(job.Title, job.Edition, job.Texts, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var failure = e as WriterException ?? new WriterException(
                e is JsonException ? WriterFailure.Content : WriterFailure.Unavailable, "Die KI hat nicht richtig geantwortet.");
            // Without the exception, which could quote a request.
            logger.LogWarning("No description for {Game}: {Reason}", job.Title,
                e is WriterException ? e.Message : e.GetType().Name);
            schedule.Failed(job.Id, failure, revision);
            // Its text may be waiting for the check, so this game comes first after the pause.
            if (failure.Failure == WriterFailure.RateLimited)
                await ForgetTryAsync(job.Id, ct);
            return;
        }
        schedule.Succeeded(job.Id, revision);

        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([job.Id], ct) is not { IsMissing: false } game)
                return;
            await media.UpdateAsync(db, game, () =>
            {
                var german = texts?.German is { } de ? DescriptionMarkdown.Render(de, job.Title) : null;
                var english = texts?.English is { } en ? DescriptionMarkdown.Render(en, job.Title) : null;
                // Meanwhile the game may belong to another entry.
                if (_revisions.GetValueOrDefault(job.Id) != job.Revision || game.ReloadRequested
                    || game.DetailsSource != job.Source || game.MatchState is not ("sure" or "manual"))
                    return Task.CompletedTask;
                if ((game.DescriptionBy is null || game.WritingRequested) && (german ?? english) is not null)
                {
                    // Only what the AI got is named with its text.
                    game.DescriptionSources = string.Join(' ', job.Texts.Select(t => t.Source).Distinct());
                    game.Description = german ?? game.Description;
                    game.DescriptionEn = english ?? game.DescriptionEn;
                    game.DescriptionBy = texts!.By;
                }
                (game.WriterCheckedAt, game.WritingRequested) = (time.GetUtcNow().UtcDateTime, false);
                return Task.CompletedTask;
            }, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private async Task ForgetTryAsync(Guid id, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        _triedByWriter.Remove(id);
        _lock.Release();
    }

    /// <param name="decide">Nothing better is to be expected about whether an old text was edited by hand.</param>
    private static void ApplyTexts(Game game, Answers answers, DateTime now, bool decide)
    {
        // A text from before both languages were looked up may have been edited in "game.nfo" without anybody knowing.
        var isOld = game is { TextsCheckedAt: null, DescriptionBy: null, DescriptionSources: null, Description: not null };
        if (isOld && !decide)
        {
            game.DescriptionEn ??= StoreText.Fallback(answers.Texts, "en");
            return;
        }
        if (isOld && !answers.IsUnedited(game.Description!))
        {
            game.OwnDescription ??= game.Description;
            game.Description = null;
        }

        // Written texts stay.
        if (game.DescriptionBy is null && answers.Texts.Count > 0)
        {
            var german = StoreText.Fallback(answers.Texts, "de");
            var english = StoreText.Fallback(answers.Texts, "en");
            var sources = string.Join(' ', answers.Texts.Select(t => t.Source).Distinct());
            // With a source missing, the new texts only fill gaps: they may be worse than what is there.
            game.Description = answers.TextsComplete ? german : game.Description ?? german;
            game.DescriptionEn = answers.TextsComplete ? english : game.DescriptionEn ?? english;
            game.DescriptionSources = answers.TextsComplete ? sources : game.DescriptionSources ?? sources;
        }
        if (answers.TextsComplete)
            game.TextsCheckedAt = now;
    }

    /// <param name="IsComplete">False if a source that could know more did not answer.</param>
    private record Answer<T>(T? Found, bool IsComplete);
    private record Art(Cover? Banner, Cover? Logo);
    private record WriteJob(Guid Id, string Title, string? Edition, List<SourceText> Texts, string? Source, int Revision);

    /// <param name="Details">Of the shop whose entry the game belongs to.</param>
    /// <param name="Texts">Of all sources that fit to the entry.</param>
    /// <param name="Former">See <see cref="GameDetails.Former"/>, of all shops.</param>
    /// <param name="Failed">The pauses of the sources that did not answer.</param>
    private record Answers(
        GameDetails? Details, bool DetailsComplete, List<SourceText> Texts, bool TextsComplete, List<string> Former,
        List<string> Failed)
    {
        /// <summary>Whether Archieve made this German text itself. Whitespace does not count.</summary>
        public bool IsUnedited(string text)
        {
            var wanted = Collapse(text);
            // The second kind for folders whose text was written while a source was missing.
            return Former.Concat(Texts.Where(t => t.Language == "de").Select(t => StoreText.Fallback([t], "de")!))
                .Any(made => Collapse(made) == wanted);

            static string Collapse(string text) =>
                string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        }
    }

    private async Task<Answers> AskSourcesAsync(
        AsyncServiceScope scope, Game game, Candidate entry, bool needsDetails, CancellationToken ct)
    {
        GameDetails? details = null;
        var detailsComplete = true;
        var texts = new List<SourceText>();
        var former = new List<string>();
        var failed = new List<string>();
        // The shop of the entry first: Steam adds to a GOG game, not the other way round.
        foreach (var source in scope.ServiceProvider.GetServices<IDetailsSource>())
        {
            var own = entry.Source != "" && entry.Shop == source.Name;
            var pause = own ? source.Name : source.Name + TextOnly;
            var (found, answered) = await pauses.AskAsync(pause,
                () => source.FindDetailsAsync(game, entry, needsDetails && own, ct), ct);
            if (!answered)
                failed.Add(pause);
            if (own)
                (details, detailsComplete) = (found, answered);
            if (found is null)
                continue;
            texts.AddRange(found.Texts);
            if (found.Former is not null)
                former.Add(found.Former);
        }

        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        var (_, reached) = await pauses.AskAsync<object>(WikipediaName, async () =>
        {
            var shown = entry.Entity;
            if (shown is null)
            {
                var found = await wikipedia.SearchByTitleAsync(game.Title, ct);
                // Without an entry, the best hit is shown as a guess.
                shown = entry.Source != ""
                    ? found.FirstOrDefault(e => GameEvidence.FitsTo(entry, game, e.Id, e.Names.Concat(e.Articles.Values), e.Years))
                    // Without "(Computerspiel)" and the like.
                    : TitleMatch.Best(game.Title, [.. found.SelectMany(e => e.Names.Concat(e.Articles.Values)
                        .Select(n => Tuple.Create(e, TitleMatch.SearchTerm(n))))], n => n.Item2)?.Item1;
            }
            if (shown is not null)
                texts.AddRange(await wikipedia.ArticlesAsync(shown, ct));
            return null;
        }, ct);
        if (!reached)
            failed.Add(WikipediaName);
        return new(details, detailsComplete, texts, failed.Count == 0, former, failed);
    }

    private async Task<Answer<Art>> FindArtAsync(AsyncServiceScope scope, Game game, CancellationToken ct)
    {
        Cover? banner = null, logo = null;
        var complete = true;
        var entry = Entry.Of(game);
        var wantsBanner = Wants(game, game.BannerSource);
        var wantsLogo = Wants(game, game.LogoSource);
        foreach (var source in scope.ServiceProvider.GetServices<IArtSource>().Where(s => s.IsConfigured))
        {
            // Not the pause of the details: missing pictures must not hold them up.
            var (_, answered) = await pauses.AskAsync<object>(source.Name + ArtOnly, async () =>
            {
                if (wantsBanner)
                    banner ??= await source.FindBannerAsync(entry, ct);
                if (wantsLogo)
                    logo ??= await source.FindLogoAsync(entry, ct);
                return null;
            }, ct);
            complete &= answered;
            if ((banner is not null || !wantsBanner) && (logo is not null || !wantsLogo))
                return new(new Art(banner, logo), true);
        }
        return new(new Art(banner, logo), complete);
    }

    private static bool IsForTextsOnly(string pause) =>
        pause == WikipediaName || pause.EndsWith(TextOnly, StringComparison.Ordinal);

    /// <param name="details">Null for an entry without a shop page.</param>
    private async Task ApplyAsync(Game game, Candidate entry, GameDetails? details)
    {
        // "game.nfo" may know these already, and the year in the folder name is meant for exactly this game.
        if (game.Genre is null && details?.Genre is { } genre)
            game.Genre = game.FoundGenre = genre;
        if (game.Developer is null && details?.Developer is { } developer)
            game.Developer = game.FoundDeveloper = developer;
        if (game.Year is null && (details?.Year ?? entry.Year) is { } year)
            game.Year = game.FoundYear = year;
        // Pictures in the game's folder are there on purpose.
        if (details is null || details.Pictures.Count == 0 || !Wants(game, game.PicturesSource)
            || !MakeRoom(game, GameMedia.ScreenshotKind, game.PicturesSource))
            return;
        var count = 0;
        foreach (var picture in details.Pictures)
            if (await store.SaveAsync(game.Id, picture, $"{count}"))
                count++;
        (game.PictureCount, game.PicturesSource) = (count, count > 0 ? details.Source : null);
    }

    // Whether a picture from online is wanted in place of what the game has.
    private static bool Wants(Game game, string? have) =>
        have is null || game.ReplacePictures && have.StartsWith(GameMedia.FromFolder, StringComparison.Ordinal);

    // Removes the files that the new picture replaces, which is only allowed for some.
    private bool MakeRoom(Game game, string kind, string? have)
    {
        if (have is null)
            return true;
        if (!media.MayReplace(game, kind))
            return false;
        media.RemovePictures(game, kind);
        return true;
    }

    private async Task<bool> SaveArtAsync(Game game, string kind, string? have, Cover art) =>
        Wants(game, have) && PictureStore.TypeOf(art.Content) is not null && MakeRoom(game, kind, have)
        && await store.SaveAsync(game.Id, art.Content, kind);
}

public enum WritingRequest { Accepted, NoGame, NoEntry, NotMatched }
