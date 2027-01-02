using System.Security.Claims;
using Archieve.Server.Auth;
using Archieve.Server.Data;
using Archieve.Server.Library;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Api;

public record WishSearch(List<WishHit> Hits, string? Problem);

/// <summary>One result of the shop search for a game to wish for.</summary>
/// <param name="InLibrary">"yes", "maybe" or null.</param>
/// <param name="Game">The game of the library that it is or may be.</param>
/// <param name="Wish">The wish there already is for this game.</param>
public record WishHit(
    string Source, string Shop, string Title, int? Year, string? Picture, string Address,
    string? InLibrary, WishGame? Game, WishRef? Wish);

/// <summary>A game of the library that a wish refers to.</summary>
/// <param name="IsReady">The library shows it, see <see cref="Game.IsReady"/>.</param>
public record WishGame(Guid Id, string Title, bool IsReady);

public record WishRef(Guid Id, string State, int Count, bool IsMine, string? Reason);

/// <summary>A wish as the signed-in user sees it.</summary>
/// <param name="Source">To join the wish with, which needs no request to the shop.</param>
/// <param name="Count">How many users wish for it.</param>
/// <param name="IsNew">A decision that the signed-in user has not seen yet.</param>
/// <param name="Game">The game that fulfilled the wish.</param>
/// <param name="Users">This and what follows is for admins only.</param>
/// <param name="Price">Null if the shop never answered.</param>
public record WishInfo(
    Guid Id, string Source, string Title, int? Year, string Shop, string Address, string Cover, string State, string? Reason,
    DateTime CreatedAt, int Count, bool IsMine, bool IsNew, WishGame? Game,
    List<string>? Users, WishPrice? Price, WishSuggestion? Suggestion);

/// <summary>The price of a wished game when it was last checked.</summary>
/// <param name="Cents">0 is free, null if the shop names no price.</param>
public record WishPrice(long? Cents, string? Currency, DateTime CheckedAt);

/// <summary>A game of the library that may fulfil a wish.</summary>
/// <param name="IsWaiting">It surely is the wished game, which is ticked off once it is ready.</param>
public record WishSuggestion(Guid Id, string Title, int? Year, bool IsWaiting);

/// <summary>How much there is to see about wishes.</summary>
/// <param name="Waiting">For admins: wishes that want a decision.</param>
public record WishNews(int News, int Waiting);

public record WishRequest(string? Source);

public record WishChange(string? State, string? Reason = null, Guid? GameId = null);

public record NotGame(Guid GameId);

/// <summary>The games users miss. Everyone may wish, admins decide.</summary>
public static class WishEndpoints
{
    private const int MaxReason = 300;

    public static void Map(RouteGroupBuilder api)
    {
        var user = api.MapGroup("/wishes").RequireAuthorization();
        user.MapGet("/search", Search);
        user.MapGet("", List);
        user.MapPost("", Add);
        user.MapDelete("/{id:guid}/mine", Withdraw);
        user.MapGet("/{id:guid}/cover", Cover);
        user.MapGet("/news", News);
        user.MapPost("/seen", Seen);

        var admin = api.MapGroup("/wishes").RequireAuthorization(SessionAuth.AdminPolicy);
        admin.MapPut("/{id:guid}", Change);
        admin.MapPut("/{id:guid}/not-game", Reject);
        admin.MapDelete("/{id:guid}", Delete);
        admin.MapPost("/prices", Prices);
    }

    private static async Task<IResult> Search(
        string? query, ClaimsPrincipal principal, ArchieveDb db, GameMatcher matcher, CancellationToken ct)
    {
        var term = query?.Trim() ?? "";
        if (MatchEndpoints.CheckQuery(term) is { } problem)
            return problem;
        var result = await matcher.FindAsync(new Game { Title = term, Folder = "" }, term, ct);
        var wishes = await db.Wishes.AsNoTracking().Include(w => w.Users).ToListAsync(ct);
        var games = await WishList.GamesAsync(db, ct);
        var user = SessionAuth.UserId(principal);

        return Results.Ok(new WishSearch(
            [.. result.Candidates.Where(c => c.Shop is "Steam" or "GOG").Select(Hit)],
            MatchEndpoints.ProblemOf(result.Failed)));

        WishHit Hit(Candidate c)
        {
            var wish = wishes.Where(w => WishList.IsSameGame(c, WishList.EntryOf(w)))
                // One whose game is gone again can be wished anew.
                .Where(w => w.State != Data.Wish.Done || w.GameId is not { } id || games.Any(g => g.Id == id))
                .OrderByDescending(w => w.Source == c.Source).FirstOrDefault();
            var (owned, game) = WishList.Find(c, games, wish?.NotGames);
            return new WishHit(
                c.Source, c.Shop, c.Title, c.Year,
                c.Shop == "Steam" || matcher.PictureOf(c.Source) is not null ? $"/api/match/picture/{c.Source}" : null,
                c.Address,
                owned switch { Owned.Yes => "yes", Owned.Maybe => "maybe", _ => null },
                game is null ? null : new WishGame(game.Id, game.Title, game.IsReady),
                wish is null ? null : new WishRef(
                    wish.Id, wish.State, wish.Users.Count, wish.Users.Any(u => u.UserId == user), wish.Reason));
        }
    }

    private static async Task<List<WishInfo>> List(ClaimsPrincipal principal, ArchieveDb db, CancellationToken ct)
    {
        var user = SessionAuth.UserId(principal);
        var isAdmin = principal.IsInRole(SessionAuth.AdminPolicy);
        var wishes = db.Wishes.AsNoTracking();
        if (!isAdmin)
            wishes = wishes.Where(w => w.State == Data.Wish.Open || w.State == Data.Wish.Accepted
                || w.Users.Any(u => u.UserId == user));
        return await InfosAsync(
            await wishes.Include(w => w.Users).ThenInclude(u => u.User)
                .OrderByDescending(w => w.CreatedAt).ThenByDescending(w => w.Id).ToListAsync(ct),
            principal, db, ct);
    }

    private static async Task<IResult> Add(
        WishRequest? body, ClaimsPrincipal principal, ArchieveDb db, WishList wishes, CancellationToken ct)
    {
        if (body?.Source is not { } source || !GameMatcher.IsSource(source)
            || source.StartsWith("wikidata:", StringComparison.Ordinal)
            || source.StartsWith("igdb:", StringComparison.Ordinal))
            return Problems.Invalid("Diesen Eintrag gibt es nicht. Wähle einen aus der Suche.");
        var (id, refused) = await wishes.WishAsync(source, SessionAuth.UserId(principal), ct);
        return refused ?? await OneAsync(id, principal, db);
    }

    private static async Task<IResult> Change(
        Guid id, WishChange? body, ClaimsPrincipal principal, ArchieveDb db, WishList wishes)
    {
        if (body?.State is not (Data.Wish.Open or Data.Wish.Accepted or Data.Wish.Declined or Data.Wish.Done))
            return Problems.Invalid("Möglich sind die Zustände open, accepted, declined und done.");
        var reason = body.State == Data.Wish.Declined && body.Reason?.Trim() is { Length: > 0 } given ? given : null;
        if (reason is not null && (reason.Length > MaxReason || reason.Any(char.IsControl)))
            return Problems.Invalid($"Die Begründung darf höchstens {MaxReason} Zeichen lang sein, ohne Zeilenumbrüche.");
        return await wishes.ChangeAsync(id, body.State, reason, body.GameId, SessionAuth.UserId(principal))
            ?? await OneAsync(id, principal, db);
    }

    private static async Task<IResult> Reject(
        Guid id, NotGame? body, ClaimsPrincipal principal, ArchieveDb db, WishList wishes)
    {
        if (body is null || body.GameId == Guid.Empty)
            return Problems.Invalid("Gib an, welches Spiel nicht das gewünschte ist.");
        return await wishes.RejectGameAsync(id, body.GameId) ?? await OneAsync(id, principal, db);
    }

    private static async Task<IResult> Withdraw(Guid id, ClaimsPrincipal principal, WishList wishes) =>
        await wishes.WithdrawAsync(id, SessionAuth.UserId(principal)) ?? Results.NoContent();

    private static async Task<IResult> Delete(Guid id, WishList wishes) =>
        await wishes.DeleteAsync(id) ?? Results.NoContent();

    private static async Task<IResult> Cover(
        Guid id, HttpContext http, WishList wishes, PictureStore pictures, CancellationToken ct) =>
        await wishes.EnsureCoverAsync(id, ct)
            ? LibraryEndpoints.SendPicture(http, pictures.Open(id))
            : Problems.NotFound("Dieses Bild gibt es nicht.");

    private static async Task<WishNews> News(ClaimsPrincipal principal, ArchieveDb db, CancellationToken ct)
    {
        var user = SessionAuth.UserId(principal);
        return new WishNews(
            await db.WishUsers.CountAsync(u => u.UserId == user && u.HasNews, ct),
            principal.IsInRole(SessionAuth.AdminPolicy) ? await WaitingAsync(db, ct) : 0);
    }

    // Open wishes, and others with a doubtful game. One that only waits for its game to be prepared needs no decision.
    private static async Task<int> WaitingAsync(ArchieveDb db, CancellationToken ct)
    {
        var open = await db.Wishes.CountAsync(w => w.State == Data.Wish.Open, ct);
        var suggested = await db.Wishes.AsNoTracking()
            .Where(w => w.State != Data.Wish.Open && w.SuggestedGameId != null).ToListAsync(ct);
        if (suggested.Count == 0)
            return open;
        var games = (await WishList.GamesAsync(db, ct)).ToDictionary(g => g.Id);
        return open + suggested.Count(w =>
            !games.TryGetValue(w.SuggestedGameId!.Value, out var game) || !WishList.IsWaiting(w, game));
    }

    private static async Task<IResult> Seen(ClaimsPrincipal principal, WishList wishes)
    {
        await wishes.SeenAsync(SessionAuth.UserId(principal));
        return Results.NoContent();
    }

    private static async Task<IResult> Prices(WishList wishes, CancellationToken ct)
    {
        await wishes.LoadPricesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> OneAsync(Guid id, ClaimsPrincipal principal, ArchieveDb db)
    {
        var wishes = await db.Wishes.AsNoTracking().Where(w => w.Id == id)
            .Include(w => w.Users).ThenInclude(u => u.User).ToListAsync();
        return wishes.Count == 0
            ? WishList.NoWish()
            : Results.Ok((await InfosAsync(wishes, principal, db, CancellationToken.None))[0]);
    }

    private static async Task<List<WishInfo>> InfosAsync(
        List<Wish> wishes, ClaimsPrincipal principal, ArchieveDb db, CancellationToken ct)
    {
        var user = SessionAuth.UserId(principal);
        var isAdmin = principal.IsInRole(SessionAuth.AdminPolicy);
        var games = (await WishList.GamesAsync(db, ct)).ToDictionary(g => g.Id);

        return [.. wishes.Select(w =>
        {
            var own = w.Users.Find(u => u.UserId == user);
            var game = w.State == Data.Wish.Done && w.GameId is { } done ? games.GetValueOrDefault(done) : null;
            var suggestion = isAdmin && w.SuggestedGameId is { } suggested ? games.GetValueOrDefault(suggested) : null;
            return new WishInfo(
                w.Id, w.Source, w.Title, w.Years.Count > 0 ? w.Years[0] : null, WishList.EntryOf(w).Shop, w.Address,
                $"/api/wishes/{w.Id}/cover", w.State, w.Reason, w.CreatedAt, w.Users.Count,
                own is not null, own?.HasNews == true,
                game is null ? null : new WishGame(game.Id, game.Title, game.IsReady),
                isAdmin ? [.. w.Users.OrderBy(u => u.JoinedAt).Select(u => u.User.Name)] : null,
                isAdmin && w.PriceCheckedAt is { } checkedAt ? new WishPrice(w.PriceCents, w.PriceCurrency, checkedAt) : null,
                suggestion is null ? null : new WishSuggestion(
                    suggestion.Id, suggestion.Title, suggestion.Year, WishList.IsWaiting(w, suggestion)));
        })];
    }
}
