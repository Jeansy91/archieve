using System.Collections.Concurrent;
using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Looks up genre, descriptions and pictures, when somebody opens a game's page for the first time and
/// otherwise slowly in the background, see <see cref="DetailsBackground"/>. Only <see cref="WriterBackground"/>
/// lets the <see cref="IDescriptionWriter"/> write, so that nobody waits for it.
/// </summary>
public class DetailsFetcher(
    IServiceScopeFactory scopes, PictureStore store, GameMedia media, WriterSchedule schedule, TimeProvider time,
    ILogger<DetailsFetcher> logger)
{
    /// <summary>How long a source is left alone after a failure.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    private const string WikipediaName = "Wikipedia";
    private const string TextOnly = " text";
    private const string ArtOnly = " art";
    // After that many failures in a row, or incomplete tries for a game, the writer takes what is there.
    private const int EnoughTries = 3;
    private const int CachedTexts = 50;

    // One game at a time. Two people opening the same page then cause one request, not two.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pausedUntil = [];
    private readonly ConcurrentDictionary<string, int> _failures = [];
    // So that a game which keeps failing does not hold up the others.
    private readonly HashSet<Guid> _triedInBackground = [];
    private readonly HashSet<Guid> _triedByWriter = [];
    // The rest belongs to the writer and is only touched while holding the lock.
    private readonly HashSet<Guid> _lookedUp = [];
    private readonly Dictionary<Guid, int> _incomplete = [];
    // So that the sources are not asked twice shortly after one another.
    private readonly Dictionary<Guid, (string Title, Answers Answers)> _answers = [];
    private readonly SemaphoreSlim _writing = new(1, 1);

    /// <summary>
    /// Looks up the next game that lacks something. Waits while a source of details is paused: otherwise a short
    /// failure of Steam would give many games the second choice for good. Sources that only add texts hold up
    /// nothing but the games that wait for them alone.
    /// </summary>
    /// <returns>False if there is nothing to do right now.</returns>
    public async Task<bool> FetchNextAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_pausedUntil.Keys.Any(name => !IsForTextsOnly(name) && IsPaused(name)))
                return false;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var textsPaused = _pausedUntil.Keys.Any(name => IsForTextsOnly(name) && IsPaused(name));
            var open = await db.Games
                .Where(g => !g.IsMissing && (g.DetailsCheckedAt == null || g.ArtCheckedAt == null
                    || !textsPaused && g.TextsCheckedAt == null))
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
            await _lock.WaitAsync(ct);
            try
            {
                // Waits for sources with a short failure, not for those that keep failing.
                if (_pausedUntil.Keys.Any(name => !name.EndsWith(ArtOnly, StringComparison.Ordinal) && IsPaused(name)
                    && _failures.GetValueOrDefault(name) < EnoughTries))
                    return false;
                var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
                var open = await db.Games
                    .Where(g => !g.IsMissing && (g.WritingRequested || g.DescriptionBy == null && g.WriterCheckedAt == null))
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

    /// <summary>Lets the writer write this game again.</summary>
    public async Task<bool> RequestWritingAsync(Guid id)
    {
        await _lock.WaitAsync();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync(id) is not { IsMissing: false } game)
                return false;
            (game.WritingRequested, game.WriterCheckedAt) = (true, null);
            await db.SaveChangesAsync();
            schedule.Forget(id);
            _triedByWriter.Remove(id);
            _incomplete.Remove(id);
            _answers.Remove(id);
            return true;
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
        var needsDetails = game.DetailsCheckedAt is null;
        var answers = needsDetails || game.TextsCheckedAt is null
            ? await AskSourcesAsync(scope, game, needsDetails, ct)
            : null;
        var detailsComplete = !needsDetails || answers!.DetailsComplete;
        // Needs to know which game it is at the shop, so the details come first.
        var art = detailsComplete && game.ArtCheckedAt is null
            ? await FindArtAsync(scope, game, answers?.Details?.Source ?? game.DetailsSource, ct)
            : new Answer<Art>(null, false);

        // Searching takes a while. Whatever changed in the folder meanwhile is taken over first.
        await media.UpdateAsync(game, async () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            if (needsDetails && answers!.Details is { } found)
                await ApplyAsync(game, found);
            if (detailsComplete)
                game.DetailsCheckedAt ??= now;
            if (answers is not null)
                ApplyTexts(game, answers, now, decide: answers.TextsComplete);
            if (game.BannerSource is null && art.Found?.Banner is { } banner && await store.SaveAsync(game.Id, banner.Content, PictureStore.Banner))
                game.BannerSource = banner.Source;
            if (game.LogoSource is null && art.Found?.Logo is { } logo && await store.SaveAsync(game.Id, logo.Content, PictureStore.Logo))
                game.LogoSource = logo.Source;
            if (art.IsComplete)
                game.ArtCheckedAt = now;
        }, ct);
        await db.SaveChangesAsync(ct);

        _lookedUp.Add(id);
        if (answers is { TextsComplete: true, Texts.Count: > 0 } && game.DescriptionBy is null
            && scope.ServiceProvider.GetService<IDescriptionWriter>() is { IsConfigured: true }
            && (_answers.Count < CachedTexts || _answers.ContainsKey(id)))
            _answers[id] = (game.Title, answers);
    }

    /// <returns>What the writer has to do, if the texts suffice.</returns>
    private async Task<WriteJob?> PrepareAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
            return null;
        var answers = _answers.Remove(id, out var cached) && cached.Title == game.Title
            ? cached.Answers
            : await AskSourcesAsync(scope, game, needsDetails: false, ct);
        var (usable, wikiAnswered) = await SelectAsync(scope, game, answers, ct);
        var complete = answers.TextsComplete && wikiAnswered;
        if (!wikiAnswered)
            answers.Failed.Add(WikipediaName);
        var enough = complete;
        if (!enough)
        {
            var tries = _incomplete[id] = _incomplete.GetValueOrDefault(id) + 1;
            // The source may stay broken, then what is there has to do.
            enough = tries >= EnoughTries || answers.Failed.All(name => _failures.GetValueOrDefault(name) >= EnoughTries);
        }

        await media.UpdateAsync(game, () =>
        {
            var now = time.GetUtcNow().UtcDateTime;
            ApplyTexts(game, answers, now, decide: enough);
            // Nothing to write from. With a source missing that only counts if there are texts, none of them sure.
            if (enough && usable.Count == 0 && (complete || answers.Texts.Count > 0 && !answers.Failed.Contains(WikipediaName)))
                (game.WriterCheckedAt, game.WritingRequested) = (now, false);
            return Task.CompletedTask;
        }, ct);
        await db.SaveChangesAsync(ct);

        if (!enough)
            return null;
        if (usable.Count == 0)
        {
            if (game.WriterCheckedAt is null)
                schedule.Skip(id);
            return null;
        }
        return new WriteJob(game.Id, game.Title, game.Edition, usable);
    }

    /// <summary>The texts for the writer: only those that are surely about this game.</summary>
    /// <returns>Answered is false if Wikipedia could not be asked for something that may help.</returns>
    private async Task<(List<SourceText> Texts, bool Answered)> SelectAsync(
        AsyncServiceScope scope, Game game, Answers answers, CancellationToken ct)
    {
        // An admin who asks for a new text has seen the found one and means that it is the right game.
        var trusted = game.WritingRequested;
        var sure = GameEvidence.Sure(game, answers.Hits, trusted);
        List<SourceText> texts = [.. sure.SelectMany(h => h.Details.Texts)];
        var shown = answers.Texts.Where(t => t.Source.StartsWith("wikipedia:", StringComparison.Ordinal)).ToList();
        var entry = sure.Select(h => h.Entity).FirstOrDefault(e => e is not null);
        // No shop knows the game, then what is shown is what the admin means.
        if (entry is null && trusted && answers.Hits.Count == 0)
            return (shown, true);
        if (entry is not null && entry.Id == answers.Shown?.Id)
            return ([.. texts, .. shown], true);

        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        var (articles, answered) = await AskAsync<List<SourceText>>(WikipediaName, WikipediaName, async () =>
        {
            entry ??= (await wikipedia.SearchByTitleAsync(game.Title, ct)).FirstOrDefault(e => trusted && answers.Hits.Count > 0
                ? GameEvidence.FitsTo(answers.Hits[0], game, e.Id, e.Names.Concat(e.Articles.Values), e.Years)
                : GameEvidence.IsSure(game, e));
            return entry is null ? [] : await wikipedia.ArticlesAsync(entry, ct);
        }, ct);
        texts.AddRange(articles ?? []);
        return (texts, answered);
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
        schedule.Succeeded(revision);

        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([job.Id], ct) is not { IsMissing: false } game)
                return;
            await media.UpdateAsync(game, () =>
            {
                var german = texts?.German is { } de ? DescriptionMarkdown.Render(de, job.Title) : null;
                var english = texts?.English is { } en ? DescriptionMarkdown.Render(en, job.Title) : null;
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
            await db.SaveChangesAsync(ct);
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
    private record WriteJob(Guid Id, string Title, string? Edition, List<SourceText> Texts);

    /// <param name="Details">Of the first shop that has the game.</param>
    /// <param name="Texts">Of all sources, as they are shown.</param>
    /// <param name="Hits">Of all shops, for choosing what the writer gets.</param>
    /// <param name="Shown">The Wikidata entry whose articles are among the texts.</param>
    /// <param name="Former">See <see cref="GameDetails.Former"/>, of all shops.</param>
    /// <param name="Failed">The pauses of the sources that did not answer.</param>
    private record Answers(
        GameDetails? Details, bool DetailsComplete, List<SourceText> Texts, List<ShopHit> Hits, WikiGame? Shown,
        bool TextsComplete, List<string> Former, List<string> Failed)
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

    private async Task<Answers> AskSourcesAsync(AsyncServiceScope scope, Game game, bool needsDetails, CancellationToken ct)
    {
        // A new search may find a better match, for example after the folder was renamed.
        var known = needsDetails ? null : $"{game.DetailsSource} {game.DescriptionSources}";
        GameDetails? details = null;
        var texts = new List<SourceText>();
        var hits = new List<ShopHit>();
        var former = new List<string>();
        var failed = new List<string>();
        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IDetailsSource>())
        {
            var first = details is null;
            var pause = first ? source.Name : source.Name + TextOnly;
            var (found, answered) = await AskAsync(source.Name, pause,
                () => source.FindDetailsAsync(game.Title, known, needsDetails && first, ct), ct);
            complete &= answered;
            if (!answered)
                failed.Add(pause);
            if (found is null)
                continue;
            details ??= found;
            texts.AddRange(found.Texts);
            if (found.Former is not null)
                former.Add(found.Former);
            hits.Add(new ShopHit(found));
        }
        var detailsComplete = details is not null || complete;

        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        WikiGame? shown = null;
        var (_, reached) = await AskAsync<object>(WikipediaName, WikipediaName, async () =>
        {
            var title = GameEvidence.TitleOf(game);
            foreach (var hit in hits)
                if (hit.Details.Claim is { } claim)
                    hit.Entity = await wikipedia.FindByClaimAsync(claim, title, ct);
            // Shown are the articles of the first shop page. Another shop than Steam only counts if it means the same game.
            var claimed = hits.Where(h => h.Details.Claim is not null
                && (h.Details.Source.StartsWith("steam:", StringComparison.Ordinal) || GameEvidence.IsSure(game, h))).ToList();
            shown = claimed.Select(h => h.Entity).FirstOrDefault(e => e is not null);
            if (claimed.Count == 0 && complete)
            {
                var names = (await wikipedia.SearchByTitleAsync(game.Title, ct))
                    // Without "(Computerspiel)" and the like.
                    .SelectMany(e => e.Names.Concat(e.Articles.Values).Select(n => Tuple.Create(e, TitleMatch.SearchTerm(n))))
                    .ToList();
                shown = TitleMatch.Best(game.Title, names, n => n.Item2)?.Item1;
            }
            if (shown is not null)
                texts.AddRange(await wikipedia.ArticlesAsync(shown, ct));
            return null;
        }, ct);
        if (!reached)
            failed.Add(WikipediaName);
        return new(details, detailsComplete, texts, hits, shown, complete && reached, former, failed);
    }

    private async Task<Answer<Art>> FindArtAsync(AsyncServiceScope scope, Game game, string? details, CancellationToken ct)
    {
        Cover? banner = null, logo = null;
        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IArtSource>().Where(s => s.IsConfigured))
        {
            // Not the pause of the details: missing pictures must not hold them up.
            var (_, answered) = await AskAsync<object>(source.Name, source.Name + ArtOnly, async () =>
            {
                if (game.BannerSource is null)
                    banner ??= await source.FindBannerAsync(game.Title, details, ct);
                if (game.LogoSource is null)
                    logo ??= await source.FindLogoAsync(game.Title, details, ct);
                return null;
            }, ct);
            complete &= answered;
            if ((banner is not null || game.BannerSource is not null) && (logo is not null || game.LogoSource is not null))
                return new(new Art(banner, logo), true);
        }
        return new(new Art(banner, logo), complete);
    }

    /// <summary>Leaves a source alone for a while after a failure.</summary>
    private async Task<(T? Found, bool Answered)> AskAsync<T>(string name, string pause, Func<Task<T?>> ask, CancellationToken ct)
        where T : class
    {
        if (IsPaused(pause))
            return (null, false);
        try
        {
            var found = await ask();
            _failures.TryRemove(pause, out _);
            return (found, true);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or TimeoutException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "{Source} did not answer properly.", name);
            _pausedUntil[pause] = time.GetUtcNow() + Pause;
            _failures.AddOrUpdate(pause, 1, (_, count) => count + 1);
            return (null, false);
        }
    }

    private static bool IsForTextsOnly(string pause) =>
        pause == WikipediaName || pause.EndsWith(TextOnly, StringComparison.Ordinal);

    private bool IsPaused(string name) => _pausedUntil.TryGetValue(name, out var until) && time.GetUtcNow() < until;

    private async Task ApplyAsync(Game game, GameDetails details)
    {
        // "game.nfo" may know these already, and the year in the folder name is meant for exactly this game, a search can find a remake.
        game.Genre ??= details.Genre;
        game.Developer ??= details.Developer;
        game.Year ??= details.Year;
        game.DetailsSource = details.Source;
        // Pictures in the game's folder are there on purpose.
        if (game.PicturesSource is not null)
            return;
        foreach (var picture in details.Pictures)
            if (await store.SaveAsync(game.Id, picture, $"{game.PictureCount}"))
                game.PictureCount++;
        if (game.PictureCount > 0)
            game.PicturesSource = details.Source;
    }
}
