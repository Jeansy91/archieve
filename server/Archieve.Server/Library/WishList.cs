using Archieve.Server.Api;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>Whether a game of the library is a wished one.</summary>
public enum Owned { No, Maybe, Yes }

/// <summary>
/// The games users miss. Everything that changes wishes goes through here and one lock, so that two people wishing at
/// once make one wish. No website is asked while holding it.
/// </summary>
public class WishList(
    IServiceScopeFactory scopes, GameMatcher matcher, SourcePauses pauses, PictureStore pictures, TimeProvider time,
    ILogger<WishList> logger)
{
    private const int MaxOpen = 50;
    private const int SteamBatch = 50;
    // Each one is a request of its own.
    private const int MaxGogPrices = 20;
    private static readonly TimeSpan PriceLifetime = TimeSpan.FromHours(24);

    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly SemaphoreSlim _prices = new(1, 1);

    /// <summary>What a shop says about an entry that is about to be wished.</summary>
    private record Found(Candidate Entry, string? Picture, StorePrice? Price, bool PriceAnswered);

    private record Wished(Guid Id, IResult? Refused);

    /// <summary>The wish as an entry online, to compare it with games.</summary>
    public static Candidate EntryOf(Wish wish)
    {
        var entry = new Candidate(wish.Source, wish.Address);
        foreach (var name in wish.Names.Prepend(wish.Title))
            entry.Add(name);
        foreach (var year in wish.Years)
            entry.Add(year);
        return entry;
    }

    /// <summary>Only what <see cref="Compare"/> and the answers need.</summary>
    public static Task<List<Game>> GamesAsync(ArchieveDb db, CancellationToken ct) =>
        db.Games.AsNoTracking().Where(g => !g.IsMissing).OrderBy(g => g.Title)
            .Select(g => new Game
            {
                Id = g.Id, Title = g.Title, Folder = "", Edition = g.Edition, Year = g.Year,
                DetailsSource = g.DetailsSource, MatchState = g.MatchState, MatchName = g.MatchName, MoreTexts = g.MoreTexts,
                StartEntries = g.StartEntries, Offered = g.Offered,
            })
            .ToListAsync(ct);

    public static Owned Compare(Candidate wish, Game game)
    {
        var known = game.MatchState is "sure" or "manual";
        var sources = game.TextLinks().Select(l => l.Source).ToList();
        if (sources.Contains(wish.Source))
            return known ? Owned.Yes : Owned.Maybe;
        var title = GameEvidence.TitleOf(game);
        if (!wish.Names.Any(n => TitleMatch.IsSame(title, n) || game.MatchName is { } match && TitleMatch.IsSame(match, n)))
            return Owned.No;
        // An original and its remake.
        if (game.Year is { } year && wish.Years.Count > 0 && wish.Years.All(y => Math.Abs(y - year) > 1))
            return Owned.No;
        var otherEntry = sources.Any(s => s.StartsWith(wish.Source[..(wish.Source.IndexOf(':') + 1)], StringComparison.Ordinal));
        return known && game.Year is not null && wish.Years.Count > 0 && !otherEntry ? Owned.Yes : Owned.Maybe;
    }

    /// <summary>
    /// The best game for a wish, without those an admin ruled out. Of several that surely are it, a ready one counts.
    /// </summary>
    public static (Owned Owned, Game? Game) Find(Candidate wish, IEnumerable<Game> games, ICollection<Guid>? not = null)
    {
        Game? waiting = null, maybe = null;
        foreach (var game in games.Where(g => not?.Contains(g.Id) != true))
        {
            switch (Compare(wish, game))
            {
                case Owned.Yes when game.IsReady:
                    return (Owned.Yes, game);
                case Owned.Yes:
                    waiting ??= game;
                    break;
                case Owned.Maybe:
                    maybe ??= game;
                    break;
            }
        }
        if (waiting is not null)
            return (Owned.Yes, waiting);
        return (maybe is null ? Owned.No : Owned.Maybe, maybe);
    }

    /// <summary>Whether two entries are about the same game, so that they make one wish.</summary>
    public static bool IsSameGame(Candidate a, Candidate b) =>
        a.Source == b.Source
        || a.Shop != b.Shop && a.Names.Any(x => b.Names.Any(y => TitleMatch.IsSame(x, y)))
            && (a.Years.Count == 0 || b.Years.Count == 0 || a.Years.Any(x => b.Years.Any(y => Math.Abs(x - y) <= 1)));

    /// <summary>A new wish for a "steam:" or "gog:" entry, or joining the one for the same game.</summary>
    /// <returns>The wish, or the problem to show instead.</returns>
    public async Task<(Guid Id, IResult? Refused)> WishAsync(string source, Guid user, CancellationToken ct)
    {
        // An entry that is a wish already needs no request.
        if (await LockedAsync(db => JoinAsync(db, source, null, user)) is { } joined)
            return (joined.Id, joined.Refused);

        var game = new Game { Title = "", Folder = "" };
        matcher.Forget(source); // The price on a remembered page may be old.
        var (entry, failed) = await matcher.ByIdAsync(game, source, ct);
        if (entry is null)
        {
            var shop = new Candidate(source, "").Shop;
            return (default, failed.Contains(shop)
                ? Problems.Conflict($"{shop} antwortet gerade nicht. Versuche es später noch einmal.")
                : Problems.Invalid("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche."));
        }
        var found = await WithPriceAsync(entry, ct);
        var wished = (await LockedAsync(db => JoinAsync(db, source, found, user)))!;
        return (wished.Id, wished.Refused);
    }

    private async Task<Found> WithPriceAsync(Candidate entry, CancellationToken ct)
    {
        if (entry.Page is { } page)
            return new Found(entry, page.HeaderImage, page.Price(), true);
        // The page of a game at GOG has neither price nor cover, the catalogue has both.
        var (products, answered) = await ProductsAsync(entry.Title, ct);
        var product = products?.FirstOrDefault(p => $"gog:{p.Id}" == entry.Source);
        entry.Add(StoreText.YearIn(product?.ReleaseDate));
        return new Found(entry, product?.Cover, product?.Price, answered);
    }

    private async Task<(List<GogProduct>? Products, bool Answered)> ProductsAsync(string title, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var gog = scope.ServiceProvider.GetRequiredService<GogCatalog>();
        return await pauses.AskAsync<List<GogProduct>>("GOG", async () => await gog.ProductsAsync(title, ct), ct);
    }

    /// <returns>Null if the entry has to be looked up first.</returns>
    private async Task<Wished?> JoinAsync(ArchieveDb db, string source, Found? found, Guid user)
    {
        var all = await db.Wishes.Include(w => w.Users).ToListAsync();
        var games = await GamesAsync(db, CancellationToken.None);
        var same = all.Where(w => w.Source == source || found is not null && IsSameGame(found.Entry, EntryOf(w)))
            .OrderByDescending(w => w.Source == source).ToList();
        // Fulfilled by a game that is gone again.
        var gone = same.Where(w => w.State == Wish.Done && w.GameId is { } id && games.All(g => g.Id != id)).ToList();
        var existing = same.Except(gone).FirstOrDefault();
        var wanted = found?.Entry ?? (existing is null ? null : EntryOf(existing));
        if (wanted is null)
            return null;

        var (owned, game) = Find(wanted, games, existing?.NotGames);
        if (owned == Owned.Yes && game is not null)
            return Refuse(game.IsReady
                ? $"„{game.Title}“ ist schon in der Bibliothek."
                : $"„{game.Title}“ liegt schon auf dem Server und wird noch vorbereitet.");
        if (existing is { State: Wish.Declined })
            return Refuse("Dieser Wunsch wurde abgelehnt." + (existing.Reason is null ? "" : $" Begründung: {existing.Reason}"));
        if (existing is { State: Wish.Done })
            return Refuse("Dieser Wunsch ist schon erfüllt.");
        if (existing is not null && existing.Users.Any(u => u.UserId == user))
            return new Wished(existing.Id, null);
        if ((existing is null || existing.State == Wish.Open)
            && all.Count(w => w.State == Wish.Open && w.Users.Any(u => u.UserId == user)) >= MaxOpen)
            return Refuse($"Du hast schon {MaxOpen} offene Wünsche. Nimm erst einen zurück.");

        var now = time.GetUtcNow().UtcDateTime;
        if (existing is not null)
        {
            existing.Users.Add(new WishUser { WishId = existing.Id, UserId = user, JoinedAt = now });
            await db.SaveChangesAsync();
            return new Wished(existing.Id, null);
        }

        if (gone.Count > 0)
        {
            db.Wishes.RemoveRange(gone);
            await db.SaveChangesAsync();
            gone.ForEach(w => pictures.Delete(w.Id));
        }
        var (entry, picture, price, answered) = found!;
        var wish = new Wish
        {
            Source = source,
            Title = entry.Title,
            Names = [.. entry.Names],
            Years = [.. entry.Years],
            Address = entry.Address,
            PictureAddress = picture,
            CreatedAt = now,
            PriceCents = price?.Cents,
            PriceCurrency = price?.Currency,
            PriceCheckedAt = answered ? now : null,
        };
        wish.Users.Add(new WishUser { WishId = wish.Id, UserId = user, JoinedAt = now });
        db.Wishes.Add(wish);
        // A doubtful game is suggested right away.
        Check([wish], games);
        await db.SaveChangesAsync();
        return new Wished(wish.Id, null);

        static Wished Refuse(string message) => new(default, Problems.Conflict(message));
    }

    /// <summary>
    /// Ticks off the wishes whose game is surely there and ready, and suggests to the admins the doubtful ones and
    /// those that still wait to be prepared.
    /// </summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var wishes = await db.Wishes.Include(w => w.Users)
                .Where(w => w.State == Wish.Open || w.State == Wish.Accepted).ToListAsync(ct);
            if (wishes.Count == 0)
                return;
            Check(wishes, await GamesAsync(db, ct));
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    // Only for open and accepted wishes. The caller saves.
    private static void Check(List<Wish> wishes, List<Game> games)
    {
        // Nothing can be said about a game that nobody has looked up yet.
        var known = games.Where(g => g.MatchState is not null).ToList();
        foreach (var wish in wishes.Where(w => w.State is Wish.Open or Wish.Accepted))
        {
            var (owned, game) = Find(EntryOf(wish), known, wish.NotGames);
            if (owned == Owned.Yes && game!.IsReady)
            {
                (wish.State, wish.GameId, wish.Reason, wish.SuggestedGameId) = (Wish.Done, game!.Id, null, null);
                wish.Users.ForEach(u => u.HasNews = true);
            }
            else
                wish.SuggestedGameId = game?.Id;
        }
    }

    /// <summary>What an admin decided. The input is checked by the caller.</summary>
    public Task<IResult?> ChangeAsync(Guid id, string state, string? reason, Guid? gameId, Guid admin) =>
        LockedAsync(async db =>
        {
            if (await db.Wishes.Include(w => w.Users).SingleOrDefaultAsync(w => w.Id == id) is not { } wish)
                return NoWish();
            var games = await GamesAsync(db, CancellationToken.None);
            if (state == Wish.Done && gameId is { } chosen && games.All(g => g.Id != chosen))
                return Problems.Invalid("Dieses Spiel gibt es nicht mehr.");

            reason = state == Wish.Declined ? reason : null;
            var changed = state != wish.State || reason != wish.Reason;
            // Reopening says that it was not that game, otherwise the next check would tick it off again. If the game
            // is gone, it only says that it is missing again.
            if (state is Wish.Open or Wish.Accepted && wish.State == Wish.Done && wish.GameId is { } former
                && games.Any(g => g.Id == former) && !wish.NotGames.Contains(former))
                wish.NotGames.Add(former);
            if (state == Wish.Done && gameId is { } confirmed)
                wish.NotGames.Remove(confirmed);
            wish.GameId = state == Wish.Done ? gameId ?? (wish.State == Wish.Done ? wish.GameId : null) : null;
            (wish.State, wish.Reason) = (state, reason);
            if (state is Wish.Declined or Wish.Done)
                wish.SuggestedGameId = null;
            if (state == Wish.Open)
                wish.Users.ForEach(u => u.HasNews = false);
            else if (changed)
                wish.Users.Where(u => u.UserId != admin).ToList().ForEach(u => u.HasNews = true);
            Check([wish], games);
            await db.SaveChangesAsync();
            return null;
        });

    /// <summary>"This game is not the wished one."</summary>
    public Task<IResult?> RejectGameAsync(Guid id, Guid game) =>
        LockedAsync(async db =>
        {
            if (await db.Wishes.Include(w => w.Users).SingleOrDefaultAsync(w => w.Id == id) is not { } wish)
                return NoWish();
            if (!wish.NotGames.Contains(game))
                wish.NotGames.Add(game);
            if (wish.SuggestedGameId == game)
                wish.SuggestedGameId = null;
            if (wish.State == Wish.Done && wish.GameId == game)
            {
                (wish.State, wish.GameId, wish.Reason) = (Wish.Open, null, null);
                wish.Users.ForEach(u => u.HasNews = false);
            }
            Check([wish], await GamesAsync(db, CancellationToken.None));
            await db.SaveChangesAsync();
            return (IResult?)null;
        });

    /// <summary>Takes back the wish of one user. A declined one stays, so that it stays declined.</summary>
    public Task<IResult?> WithdrawAsync(Guid id, Guid user) =>
        LockedAsync(async db =>
        {
            if (await db.Wishes.Include(w => w.Users).SingleOrDefaultAsync(w => w.Id == id) is not { } wish)
                return NoWish();
            if (wish.Users.Find(u => u.UserId == user) is not { } own)
                return Problems.NotFound("Du hast dir dieses Spiel nicht gewünscht.");
            wish.Users.Remove(own);
            db.WishUsers.Remove(own);
            await DropUnwantedAsync(db, [wish]);
            return (IResult?)null;
        });

    /// <summary>Removes a wish for everybody.</summary>
    public Task<IResult?> DeleteAsync(Guid id) =>
        LockedAsync(async db =>
        {
            if (await db.Wishes.Where(w => w.Id == id).ExecuteDeleteAsync() == 0)
                return NoWish();
            pictures.Delete(id);
            return (IResult?)null;
        });

    /// <summary>Deletes a user along with the open wishes that only they had.</summary>
    /// <returns>False if there is no such user.</returns>
    public Task<bool> DeleteUserAsync(Guid user) =>
        LockedAsync(async db =>
        {
            var ids = await db.WishUsers.Where(u => u.UserId == user).Select(u => u.WishId).ToListAsync();
            if (await db.Users.Where(u => u.Id == user).ExecuteDeleteAsync() == 0)
                return false;
            await DropUnwantedAsync(db, await db.Wishes.Include(w => w.Users).Where(w => ids.Contains(w.Id)).ToListAsync());
            return true;
        });

    private async Task DropUnwantedAsync(ArchieveDb db, List<Wish> wishes)
    {
        var unwanted = wishes.Where(w => w.Users.Count == 0 && w.State != Wish.Declined).ToList();
        db.Wishes.RemoveRange(unwanted);
        await db.SaveChangesAsync();
        unwanted.ForEach(w => pictures.Delete(w.Id));
    }

    public Task SeenAsync(Guid user) =>
        LockedAsync(db => db.WishUsers.Where(u => u.UserId == user && u.HasNews)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.HasNews, false)));

    /// <summary>
    /// Asks the shops again for prices that are older than a day. Only one run at a time. A price stays as it was if
    /// its shop does not answer.
    /// </summary>
    public async Task LoadPricesAsync(CancellationToken ct)
    {
        if (!await _prices.WaitAsync(0, ct))
            return;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
            var steam = scope.ServiceProvider.GetRequiredService<SteamStore>();
            var before = time.GetUtcNow().UtcDateTime - PriceLifetime;
            var old = await db.Wishes.AsNoTracking()
                .Where(w => (w.State == Wish.Open || w.State == Wish.Accepted)
                    && (w.PriceCheckedAt == null || w.PriceCheckedAt < before))
                .OrderBy(w => w.PriceCheckedAt).ToListAsync(ct);

            var apps = old.Select(w => (Wish: w, App: StoreText.IdIn(w.Source, "steam"))).Where(w => w.App is not null);
            foreach (var batch in apps.Chunk(SteamBatch))
            {
                var ids = batch.Select(w => w.App!.Value).ToList();
                var (prices, _) = await pauses.AskAsync("Steam", () => steam.PricesAsync(ids, ct), ct);
                foreach (var (wish, app) in batch)
                    if (prices is not null && prices.TryGetValue(app!.Value, out var price))
                        // A free game has no price to name.
                        await SavePriceAsync(db, wish.Id, price ?? (wish.PriceCents == 0 ? new(0, wish.PriceCurrency) : null));
            }

            foreach (var wish in old.Where(w => StoreText.IdIn(w.Source, "gog") is not null).Take(MaxGogPrices))
            {
                var (products, answered) = await ProductsAsync(wish.Title, ct);
                if (!answered)
                    continue;
                var product = products?.FirstOrDefault(p => $"gog:{p.Id}" == wish.Source);
                // Not listed any more: what was known stays, and it is not asked again today.
                await SavePriceAsync(db, wish.Id, product is not null ? product.Price
                    : wish.PriceCents is { } cents ? new StorePrice(cents, wish.PriceCurrency) : null);
                if (product?.Cover is { } cover)
                    await db.Wishes.Where(w => w.Id == wish.Id && w.PictureAddress == null)
                        .ExecuteUpdateAsync(s => s.SetProperty(w => w.PictureAddress, cover), CancellationToken.None);
            }
        }
        finally
        {
            _prices.Release();
        }
    }

    // Only these columns, so that nothing changed meanwhile is undone.
    private async Task SavePriceAsync(ArchieveDb db, Guid id, StorePrice? price)
    {
        var (cents, currency, now) = (price?.Cents, price?.Currency, time.GetUtcNow().UtcDateTime);
        await db.Wishes.Where(w => w.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(w => w.PriceCents, cents)
            .SetProperty(w => w.PriceCurrency, currency)
            .SetProperty(w => w.PriceCheckedAt, now));
    }

    /// <summary>Stores the cover of a wish, if it is not there yet.</summary>
    /// <returns>False if there is none.</returns>
    public async Task<bool> EnsureCoverAsync(Guid id, CancellationToken ct)
    {
        if (pictures.Has(id))
            return true;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchieveDb>();
        if (await db.Wishes.AsNoTracking().SingleOrDefaultAsync(w => w.Id == id, ct) is not { } wish)
            return false;
        var picture = await ShopPicture.LoadAsync(
            wish.Source, wish.PictureAddress, scope.ServiceProvider.GetRequiredService<SteamStore>(),
            scope.ServiceProvider.GetRequiredService<GogCatalog>(), scope.ServiceProvider.GetRequiredService<Igdb>(), ct);
        if (picture is null)
        {
            logger.LogDebug("No cover for the wish {Source}.", wish.Source);
            return false;
        }
        // Not for a wish that was deleted meanwhile: nobody would remove its picture.
        return await LockedAsync(async current =>
            await current.Wishes.AnyAsync(w => w.Id == id) && await pictures.SaveAsync(id, picture));
    }

    /// <summary>The suggested game is surely the wished one, it only is not ready yet.</summary>
    public static bool IsWaiting(Wish wish, Game suggested) =>
        !suggested.IsReady && Compare(EntryOf(wish), suggested) == Owned.Yes;

    public static IResult NoWish() => Problems.NotFound("Diesen Wunsch gibt es nicht mehr.");

    private async Task<T> LockedAsync<T>(Func<ArchieveDb, Task<T>> change)
    {
        await _lock.WaitAsync();
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await change(scope.ServiceProvider.GetRequiredService<ArchieveDb>());
        }
        finally
        {
            _lock.Release();
        }
    }
}
