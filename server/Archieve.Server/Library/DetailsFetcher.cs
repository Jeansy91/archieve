using System.Collections.Concurrent;
using System.Text.Json;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>
/// Looks up genre, descriptions and pictures, when somebody opens a game's page for the first time and
/// otherwise slowly in the background, see <see cref="DetailsBackground"/>. Only the background lets the
/// <see cref="IDescriptionWriter"/> write, so that nobody waits for it.
/// </summary>
public class DetailsFetcher(
    IServiceScopeFactory scopes, PictureStore store, GameMedia media, TimeProvider time, ILogger<DetailsFetcher> logger)
{
    /// <summary>How long a source is left alone after a failure.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(5);

    private const string WikipediaName = "Wikipedia";
    private const string WriterPause = "writer";
    private const string TextOnly = " text";

    // One game at a time. Two people opening the same page then cause one request, not two.
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _pausedUntil = [];
    // So that a game which keeps failing does not hold up the others.
    private readonly HashSet<Guid> _triedInBackground = [];

    /// <summary>
    /// Looks up or writes the next game that lacks something. Waits while a source of details is paused:
    /// otherwise a short failure of Steam would give many games the second choice for good. Sources that only
    /// add texts, and the writer, hold up nothing but the games that wait for them alone.
    /// </summary>
    /// <returns>False if there is nothing to do right now.</returns>
    public async Task<bool> FetchNextAsync(CancellationToken ct = default)
    {
        WriteJob? job;
        await _lock.WaitAsync(ct);
        try
        {
            if (_pausedUntil.Keys.Any(name => !IsForTextsOnly(name) && IsPaused(name)))
                return false;
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var writing = scope.ServiceProvider.GetService<IDescriptionWriter>() is { IsConfigured: true };
            var textsPaused = _pausedUntil.Keys.Any(name => name != WriterPause && IsForTextsOnly(name) && IsPaused(name));
            var writerPaused = IsPaused(WriterPause);
            var open = await db.Games
                .Where(g => !g.IsMissing && (g.DetailsCheckedAt == null || g.ArtCheckedAt == null
                    || !textsPaused && (g.TextsCheckedAt == null
                        || writing && !writerPaused && g.DescriptionBy == null && g.WriterCheckedAt == null)))
                .OrderBy(g => g.Title).Select(g => g.Id).ToListAsync(ct);
            var next = open.Where(id => !_triedInBackground.Contains(id)).Take(1).ToList();
            if (next.Count == 0)
            {
                _triedInBackground.Clear();
                return false;
            }
            _triedInBackground.Add(next[0]);
            job = await FetchLockedAsync(next[0], write: true, ct);
        }
        finally
        {
            _lock.Release();
        }
        // Outside the lock: writing takes long, and pages must not wait for it.
        if (job is not null)
            await WriteAsync(job, ct);
        return true;
    }

    public async Task FetchAsync(Guid id)
    {
        await _lock.WaitAsync();
        try
        {
            await FetchLockedAsync(id, write: false, CancellationToken.None);
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <returns>What the writer has to do next, if anything.</returns>
    private async Task<WriteJob?> FetchLockedAsync(Guid id, bool write, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        if (await db.Games.FindAsync([id], ct) is not { IsMissing: false } game)
            return null;
        var needsDetails = game.DetailsCheckedAt is null;
        var wantsWriter = write && scope.ServiceProvider.GetService<IDescriptionWriter>() is { IsConfigured: true }
            && game is { DescriptionBy: null, WriterCheckedAt: null };
        var answers = needsDetails || game.TextsCheckedAt is null || wantsWriter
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
                ApplyTexts(game, answers, now);
            if (wantsWriter && answers is { TextsComplete: true, Texts.Count: 0 })
                game.WriterCheckedAt = now;
            if (game.BannerSource is null && art.Found?.Banner is { } banner && await store.SaveAsync(game.Id, banner.Content, PictureStore.Banner))
                game.BannerSource = banner.Source;
            if (game.LogoSource is null && art.Found?.Logo is { } logo && await store.SaveAsync(game.Id, logo.Content, PictureStore.Logo))
                game.LogoSource = logo.Source;
            if (art.IsComplete)
                game.ArtCheckedAt = now;
        }, ct);
        await db.SaveChangesAsync(ct);

        // Only from all texts, because a game is written once.
        return wantsWriter && game.DescriptionBy is null && answers is { TextsComplete: true, Texts.Count: > 0 }
            ? new WriteJob(game.Id, game.Title, answers.Texts)
            : null;
    }

    private async Task WriteAsync(WriteJob job, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IDescriptionWriter>();
        var (texts, answered) = await AskAsync(writer.Name, WriterPause, () => writer.WriteAsync(job.Title, job.Texts, ct), ct);
        if (!answered)
            return;

        await _lock.WaitAsync(ct);
        try
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            if (await db.Games.FindAsync([job.Id], ct) is not { IsMissing: false } game)
                return;
            await media.UpdateAsync(game, () =>
            {
                var german = texts?.German is { } de ? DescriptionMarkdown.Render(de, "de") : null;
                var english = texts?.English is { } en ? DescriptionMarkdown.Render(en, "en") : null;
                if (game.DescriptionBy is null && (german ?? english) is not null)
                {
                    game.Description = german ?? game.Description;
                    game.DescriptionEn = english ?? game.DescriptionEn;
                    game.DescriptionBy = writer.Name;
                }
                game.WriterCheckedAt = time.GetUtcNow().UtcDateTime;
                return Task.CompletedTask;
            }, ct);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    private static void ApplyTexts(Game game, Answers answers, DateTime now)
    {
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
    private record WriteJob(Guid Id, string Title, List<SourceText> Texts);

    /// <param name="Details">Of the first shop that has the game.</param>
    /// <param name="Texts">Of all sources.</param>
    private record Answers(GameDetails? Details, bool DetailsComplete, List<SourceText> Texts, bool TextsComplete);

    private async Task<Answers> AskSourcesAsync(AsyncServiceScope scope, Game game, bool needsDetails, CancellationToken ct)
    {
        // A new search may find a better match, for example after the folder was renamed.
        var known = needsDetails ? null : $"{game.DetailsSource} {game.DescriptionSources}";
        GameDetails? details = null;
        var texts = new List<SourceText>();
        var claims = new List<string>();
        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IDetailsSource>())
        {
            var first = details is null;
            var (found, answered) = await AskAsync(source.Name, first ? source.Name : source.Name + TextOnly,
                () => source.FindDetailsAsync(game.Title, known, needsDetails && first, ct), ct);
            complete &= answered;
            if (found is null)
                continue;
            details ??= found;
            texts.AddRange(found.Texts);
            if (found.Claim is not null)
                claims.Add(found.Claim);
        }
        var detailsComplete = details is not null || complete;

        var wikipedia = scope.ServiceProvider.GetRequiredService<Wikipedia>();
        var (articles, reached) = await AskAsync(WikipediaName, WikipediaName,
            async () => (List<SourceText>?)await wikipedia.FindAsync(game.Title, claims, details is null && complete, ct), ct);
        texts.AddRange(articles ?? []);
        return new(details, detailsComplete, texts, complete && reached);
    }

    private async Task<Answer<Art>> FindArtAsync(AsyncServiceScope scope, Game game, string? details, CancellationToken ct)
    {
        Cover? banner = null, logo = null;
        var complete = true;
        foreach (var source in scope.ServiceProvider.GetServices<IArtSource>().Where(s => s.IsConfigured))
        {
            // Not the pause of the details: missing pictures must not hold them up.
            var (_, answered) = await AskAsync<object>(source.Name, source.Name + " art", async () =>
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
            return (await ask(), true);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or TimeoutException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(e, "{Source} did not answer properly.", name);
            _pausedUntil[pause] = time.GetUtcNow() + Pause;
            return (null, false);
        }
    }

    private static bool IsForTextsOnly(string pause) =>
        pause is WikipediaName or WriterPause || pause.EndsWith(TextOnly, StringComparison.Ordinal);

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
