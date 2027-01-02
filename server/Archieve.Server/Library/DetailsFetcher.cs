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
    private const string IgdbName = "IGDB";
    private const string TextOnly = " text";
    internal const string ArtOnly = " art";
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
    private readonly Dictionary<Guid, (string Title, string Sources, Answers Answers)> _answers = [];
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
            var textsPaused = pauses.Paused.Any(name => IsForTextsOnly(name) && !name.EndsWith(ArtOnly, StringComparison.Ordinal));
            var reopened = _reopened.ToList();
            var open = await db.Games
                .Where(g => !g.IsMissing && (g.MatchState == null || reopened.Contains(g.Id) || g.ReloadRequested || g.PicturesReloadRequested
                    || g.DetailsCheckedAt == null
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
                    .Where(g => !g.IsMissing && (g.MatchState == "sure" || g.MatchState == "manual"))
                    .Where(g => g.WritingRequested || g.DescriptionBy == null && g.WriterCheckedAt == null)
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
            // Asking confirms the guess that the admin sees.
            _reopened.Remove(id);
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
        {
            _reopened.Remove(id);
            return;
        }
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
                game.SmallPictures = false;
                game.CoverCheckedAt ??= now;
                game.WriterCheckedAt ??= now;
                return Task.CompletedTask;
            }, ct);
            return;
        }

        var (entry, known) = await matcher.EntryAsync(game, ct);
        var needsDetails = game.DetailsCheckedAt is null;
        var needsTexts = needsDetails || game.TextsCheckedAt is null;
        // The further entries are only asked if something is needed from them, which may just be their names.
        var texts = needsTexts || game.MoreTexts.Any(l => l.Name is null)
            ? await EntriesAsync(game, game.MoreTexts, entry, known, ct)
            : [];
        var pictures = game.ArtCheckedAt is null || game.CoverCheckedAt is null || game.PictureEntries.Any(l => l.Name is null)
            ? await EntriesAsync(game, game.PictureLinks(), entry, known, ct)
            : [];
        // With one of them unanswered, a later one would take its place for good.
        var picturesKnown = known && pictures.All(p => p.Answered);
        var answers = known && needsTexts
            ? await AskSourcesAsync(scope, game, entry, texts, needsDetails, ct)
            : null;
        var detailsComplete = !needsDetails || answers is { DetailsComplete: true };
        var art = picturesKnown && detailsComplete && game.ArtCheckedAt is null
            ? await FindArtAsync(scope, game, pictures, ct)
            : new Answer<Art>(null, false);

        // Searching takes a while. Whatever changed in the folder meanwhile is taken over first.
        await media.UpdateAsync(db, game, async () =>
        {
            // The entries were just changed by hand, the next run loads them.
            if (game.ReloadRequested || game.PicturesReloadRequested)
                return;
            var now = time.GetUtcNow().UtcDateTime;
            if (known && entry.Source != "" && game.MatchName is null && entry.Names.Count > 0)
                (game.MatchName, game.MatchAddress) = (entry.Title, entry.Address);
            game.MoreTexts = Named(game.MoreTexts, texts);
            game.PictureEntries = Named(game.PictureEntries, pictures);
            if (needsDetails && answers is not null)
                Apply(game, entry, answers.Details);
            if (detailsComplete)
                game.DetailsCheckedAt ??= now;
            if (answers is not null)
                ApplyTexts(game, answers, now, decide: answers.TextsComplete);
            if (art.Found?.Banner is { } banner && await SaveArtAsync(game, PictureStore.Banner, game.BannerSource, banner))
                game.BannerSource = banner.Source;
            if (art.Found?.Logo is { } logo && await SaveArtAsync(game, PictureStore.Logo, game.LogoSource, logo))
                game.LogoSource = logo.Source;
            if (art.Found?.Screenshots is { } shots)
                await SaveScreenshotsAsync(game, shots);
            if (art.IsComplete)
                (game.ArtCheckedAt, game.SmallPictures) = (now, false);
        }, ct);
        if (picturesKnown)
            await FindCoverAsync(scope, db, game, new CoverRun(CoverSourcesOf(scope)), ct);
        // Writes what could not be written while the replaced files were still there.
        await media.UpdateAsync(db, game, () =>
        {
            if (game is { ArtCheckedAt: not null, DetailsCheckedAt: not null }
                && (game.CoverCheckedAt is not null || game.IsPicked(GameMedia.CoverKind)))
                game.ReplacePictures = false;
            return Task.CompletedTask;
        }, ct);

        _lookedUp.Add(game.Id);
        if (answers is { TextsComplete: true, Texts.Count: > 0 } && game.DescriptionBy is null
            && scope.ServiceProvider.GetService<IDescriptionWriter>() is { IsConfigured: true }
            && (_answers.Count < CachedTexts || _answers.ContainsKey(game.Id)))
            _answers[game.Id] = (game.Title, TextSourcesOf(game), answers);
    }

    private static string TextSourcesOf(Game game) => string.Join(' ', game.TextLinks().Select(l => l.Source));

    // The entries behind the links. The leading one is loaded already.
    private async Task<List<(Candidate Entry, bool Answered)>> EntriesAsync(
        Game game, List<GameLink> links, Candidate leading, bool known, CancellationToken ct)
    {
        var entries = new List<(Candidate, bool)>();
        foreach (var link in links)
            entries.Add(link.Source == leading.Source ? (leading, known) : await matcher.EntryAsync(game, link.Source, link.Name, ct));
        return entries;
    }

    // Names are not in "game.nfo", so they come back when the entries are loaded.
    private static List<GameLink> Named(List<GameLink> links, List<(Candidate Entry, bool Answered)> entries) =>
        [.. links.Select(link => link.Name is null
            && entries.FirstOrDefault(e => e.Entry.Source == link.Source).Entry is { Names.Count: > 0 } entry
                ? new GameLink(link.Source, entry.Title, entry.Address)
                : link)];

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

        var answers = _answers.Remove(id, out var cached) && cached.Title == game.Title && cached.Sources == TextSourcesOf(game)
            ? cached.Answers
            : null;
        if (answers is null)
        {
            var (entry, known) = await matcher.EntryAsync(game, ct);
            answers = known
                ? await AskSourcesAsync(
                    scope, game, entry, await EntriesAsync(game, game.MoreTexts, entry, known, ct), needsDetails: false, ct)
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
        return new WriteJob(game.Id, game.Title, game.Edition, answers.Texts, TextSourcesOf(game), _revisions.GetValueOrDefault(id));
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
                    || TextSourcesOf(game) != job.Sources || game.MatchState is not ("sure" or "manual"))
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
    /// <param name="Former">See <see cref="IDetailsSource.FindScreenshotsAsync"/>, only if files have to be recognised.</param>
    private record Shots(string Source, List<byte[]> Pictures, List<byte[]>? Former = null);
    private record Art(Cover? Banner, Cover? Logo, Shots? Screenshots);
    private record WriteJob(Guid Id, string Title, string? Edition, List<SourceText> Texts, string Sources, int Revision);

    /// <param name="Details">Of the shop whose entry the game belongs to.</param>
    /// <param name="Texts">Of the chosen entries, then of all other sources that fit to the leading one.</param>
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

    /// <param name="more">The further entries of the texts.</param>
    private async Task<Answers> AskSourcesAsync(
        AsyncServiceScope scope, Game game, Candidate entry, List<(Candidate Entry, bool Answered)> more, bool needsDetails,
        CancellationToken ct)
    {
        GameDetails? details = null;
        var detailsComplete = true;
        var texts = new List<SourceText>();
        var former = new List<string>();
        var failed = new List<string>();
        var shops = ShopsOf(scope);
        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();

        // The chosen entries come first, so that the leading one wins. Then whatever else fits to it.
        var chosen = more.Prepend((Entry: entry, Answered: true)).Where(e => e.Entry.Source != "").ToList();
        foreach (var (other, answered) in chosen)
        {
            if (!answered)
            {
                // An entry of IGDB stays when the access goes. It must not keep the others waiting for good.
                if (other == entry || other.Shop != IgdbName || shops.Exists(s => s.Name == IgdbName))
                    failed.Add(other.Shop);
            }
            else if (shops.Find(s => s.Name == other.Shop) is { } shop)
                await AskShopAsync(shop, other);
            else if (other.Entity is { } article)
                await AskWikipediaAsync(() => Task.FromResult<WikiGame?>(article));
        }
        foreach (var shop in shops.Where(s => chosen.All(e => e.Entry.Shop != s.Name)))
            await AskShopAsync(shop, entry);
        if (chosen.All(e => e.Entry.Shop != WikipediaName))
        {
            await AskWikipediaAsync(async () =>
            {
                if (entry.Entity is { } shown)
                    return shown;
                var found = await wikipedia.SearchByTitleAsync(game.Title, ct);
                // Without an entry, the best hit is shown as a guess.
                return entry.Source != ""
                    ? found.FirstOrDefault(e => GameEvidence.FitsTo(entry, game, e.Id, e.Names.Concat(e.Articles.Values), e.Years))
                    // Without "(Computerspiel)" and the like.
                    : TitleMatch.Best(game.Title, [.. found.SelectMany(e => e.Names.Concat(e.Articles.Values)
                        .Select(n => Tuple.Create(e, TitleMatch.SearchTerm(n))))], n => n.Item2)?.Item1;
            });
        }
        return new(
            details, detailsComplete, [.. texts.DistinctBy(t => (t.Source, t.Language))], failed.Count == 0, former,
            [.. failed.Distinct()]);

        async Task AskShopAsync(IDetailsSource source, Candidate target)
        {
            var own = target == entry && entry.Source != "" && entry.Shop == source.Name;
            var pause = own ? source.Name : source.Name + TextOnly;
            var (found, answered) = await pauses.AskAsync(pause, () => source.FindDetailsAsync(game, target, ct), ct);
            if (!answered)
                failed.Add(pause);
            if (own)
                (details, detailsComplete) = (found, answered);
            if (found is null)
                return;
            texts.AddRange(found.Texts);
            if (found.Former is not null)
                former.Add(found.Former);
        }

        async Task AskWikipediaAsync(Func<Task<WikiGame?>> find)
        {
            var (_, reached) = await pauses.AskAsync<object>(WikipediaName, async () =>
            {
                if (await find() is { } shown)
                    texts.AddRange(await wikipedia.ArticlesAsync(shown, ct));
                return null;
            }, ct);
            if (!reached)
                failed.Add(WikipediaName);
        }
    }

    /// <param name="pictures">The entries of the pictures.</param>
    private async Task<Answer<Art>> FindArtAsync(
        AsyncServiceScope scope, Game game, List<(Candidate Entry, bool Answered)> pictures, CancellationToken ct)
    {
        Cover? banner = null, logo = null;
        var complete = true;
        var wantsBanner = Wants(game, PictureStore.Banner, game.BannerSource);
        var wantsLogo = Wants(game, PictureStore.Logo, game.LogoSource);
        var sources = scope.ServiceProvider.GetServices<IArtSource>().Where(s => s.IsConfigured).ToList();
        foreach (var link in game.PictureLinks().DefaultIfEmpty())
        {
            var entry = await AskedForAsync(game, link, ct);
            foreach (var source in sources)
            {
                if (IsDone())
                    break;
                // It would not be asked, so its pause says nothing about this game.
                if (source is Igdb && entry.IgdbId is null)
                    continue;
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
            }
        }
        complete |= IsDone();

        // Screenshots are those of the first entry that has any.
        Shots? shots = null;
        var shops = ShopsOf(scope);
        var recognise = game.SmallPictures && media.StateOf(game, GameMedia.ScreenshotKind) == PictureState.Unknown;
        foreach (var (entry, _) in Wants(game, GameMedia.ScreenshotKind, game.PicturesSource) ? pictures : [])
        {
            if (shops.Find(s => s.Name == entry.Shop) is not { } shop)
                continue;
            var (found, answered) = await pauses.AskAsync<Shots>(
                shop.Name + ArtOnly,
                async () => new Shots(
                    entry.Source, await shop.FindScreenshotsAsync(entry, former: false, ct),
                    recognise ? await shop.FindScreenshotsAsync(entry, former: true, ct) : null),
                ct);
            if (!answered)
                complete = false;
            else if (found is null || found.Pictures.All(p => p.Length == 0))
                continue;
            else
                shots = found;
            break;
        }
        return new(new Art(banner, logo, shots), complete);

        bool IsDone() => (banner is not null || !wantsBanner) && (logo is not null || !wantsLogo);
    }

    // IGDB is an extra source: its outage must not stop the background for other games, whatever it is asked for.
    private static bool IsForTextsOnly(string pause) =>
        pause == WikipediaName || pause.StartsWith(IgdbName, StringComparison.Ordinal)
        || pause.EndsWith(TextOnly, StringComparison.Ordinal);

    private static List<IDetailsSource> ShopsOf(AsyncServiceScope scope) =>
        [.. scope.ServiceProvider.GetServices<IDetailsSource>().Where(s => s.IsConfigured)];

    /// <param name="details">Null for an entry without a shop page.</param>
    private static void Apply(Game game, Candidate entry, GameDetails? details)
    {
        // "game.nfo" may know these already, and the year in the folder name is meant for exactly this game.
        if (game.Genre is null && details?.Genre is { } genre)
            game.Genre = game.FoundGenre = genre;
        if (game.Developer is null && details?.Developer is { } developer)
            game.Developer = game.FoundDeveloper = developer;
        if (game.Year is null && (details?.Year ?? entry.Year) is { } year)
            game.Year = game.FoundYear = year;
    }

    private async Task SaveScreenshotsAsync(Game game, Shots shots)
    {
        // Pictures in the game's folder are there on purpose.
        if (!Wants(game, GameMedia.ScreenshotKind, game.PicturesSource))
            return;
        if (game.SmallPictures)
        {
            await ReplaceSmallPicturesAsync(game, shots);
            return;
        }
        if (!MakeRoom(game, GameMedia.ScreenshotKind, game.PicturesSource))
            return;
        var count = 0;
        foreach (var picture in shots.Pictures)
            if (await store.SaveAsync(game.Id, picture, $"{count}"))
                count++;
        (game.PictureCount, game.PicturesSource) = (count, count > 0 ? shots.Source : null);
    }

    // Puts large pictures in place of the small ones of early versions, but only where nothing of the user's can be lost.
    private async Task ReplaceSmallPicturesAsync(Game game, Shots shots)
    {
        const string kind = GameMedia.ScreenshotKind;
        // Whatever comes of it, this is decided once.
        game.SmallPictures = false;
        // All of them were deleted, so they stay away.
        if (game.PicturesSource is null)
            return;
        var state = media.StateOf(game, kind);
        if (state == PictureState.Own
            || state == PictureState.Unknown && (shots.Former is null || !media.UnknownAreAmong(game, kind, shots.Former))
            || media.ScreenshotNumbers(game) is not { } numbers)
            return;

        List<byte[]> large;
        if (numbers.Count == 0)
        {
            // Only in the data folder.
            large = [.. shots.Pictures.Where(PictureStore.IsUsable)];
            if (large.Count < game.PictureCount)
                return;
        }
        else
        {
            // Only those that are still there, single ones may have been deleted.
            if (numbers.Any(n => n > shots.Pictures.Count || !PictureStore.IsUsable(shots.Pictures[n - 1])))
                return;
            large = [.. numbers.Select(n => shots.Pictures[n - 1])];
        }

        if (state == PictureState.Unknown)
            media.AdoptPictures(game, kind);
        media.RemovePictures(game, kind);
        for (var i = 0; i < GameMedia.MaxScreenshots; i++)
        {
            if (i < large.Count)
                await store.SaveAsync(game.Id, large[i], $"{i}");
            else
                store.Delete(game.Id, $"{i}");
        }
        // Browsers keep the pictures for a year, so their addresses must change.
        (game.PictureCount, game.PicturesSource) =
            (large.Count, game.PicturesSource == shots.Source ? shots.Source + " large" : shots.Source);
    }

    // Whether a picture from online is wanted in place of what the game has. Never in place of one chosen by hand.
    private bool Wants(Game game, string kind, string? have)
    {
        if (game.IsPicked(kind))
            return false;
        if (have is null || game.ReplacePictures && have.StartsWith(GameMedia.FromFolder, StringComparison.Ordinal))
            return true;
        return kind == GameMedia.ScreenshotKind && game.SmallPictures && media.StateOf(game, kind) != PictureState.Own;
    }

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
        Wants(game, kind, have) && PictureStore.TypeOf(art.Content) is not null && MakeRoom(game, kind, have)
        && await store.SaveAsync(game.Id, art.Content, kind);
}

public enum WritingRequest { Accepted, NoGame, NoEntry, NotMatched }
