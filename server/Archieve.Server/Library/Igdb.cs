using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>IGDB allows four requests a second.</summary>
public sealed class IgdbLimit(int permits, TimeSpan window, int reserve) : RequestLimit(permits, window, reserve)
{
    public IgdbLimit() : this(3, TimeSpan.FromSeconds(1), 0)
    {
    }
}

/// <summary>Keeps the token that Twitch gave for the access, which lasts for weeks.</summary>
public sealed class IgdbTokens(TimeProvider time)
{
    private static readonly TimeSpan Early = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim _renewal = new(1, 1);
    private volatile Kept? _kept;

    private sealed record Kept(IgdbConfig For, string Token, DateTimeOffset Until);

    public async Task<string> GetAsync(
        IgdbConfig config, Func<Task<(string Token, TimeSpan Lifetime)>> fetch, CancellationToken ct)
    {
        await _renewal.WaitAsync(ct);
        try
        {
            if (_kept is { } kept && kept.For == config && time.GetUtcNow() < kept.Until - Early)
                return kept.Token;
            var now = time.GetUtcNow();
            var (token, lifetime) = await fetch();
            _kept = new(config, token, now + lifetime);
            return token;
        }
        finally
        {
            _renewal.Release();
        }
    }

    /// <summary>Only if it is still this one: another request may have renewed it already.</summary>
    public void Drop(string token)
    {
        if (_kept is { } kept && kept.Token == token)
            Interlocked.CompareExchange(ref _kept, null, kept);
    }
}

/// <summary>Twitch does not accept the access.</summary>
public sealed class IgdbRefusedException() : HttpRequestException("Twitch refuses the access to IGDB.", null, HttpStatusCode.Unauthorized);

public enum IgdbAccess { Accepted, Refused, Silent }

public enum IgdbArt { Artwork, KeyArt, KeyArtWithLogo, Logo, Cover, Ignored }

/// <summary>A picture that IGDB has of a game.</summary>
/// <param name="Type">The name of the type, only letters in lower case.</param>
public record IgdbArtwork(string ImageId, long Width, long Height, IgdbArt Kind, string Type)
{
    public bool IsLandscape => Width >= 1280 && Height > 0 && Width * 2 >= Height * 3;

    // By the words in the name, which IGDB may spell in several ways. Key art first: "with logo" is not a logo.
    public static (IgdbArt Kind, string Type) Classify(string? name)
    {
        var type = string.Concat((name ?? "").Where(char.IsLetter)).ToLowerInvariant();
        var kind = type.Contains("keyart") ? type.Contains("withlogo") ? IgdbArt.KeyArtWithLogo : IgdbArt.KeyArt
            : type.Contains("logo") ? IgdbArt.Logo
            : type.Contains("cover") ? IgdbArt.Cover
            : type.Contains("icon") || type.Contains("infographic") ? IgdbArt.Ignored
            : IgdbArt.Artwork;
        return (kind, type);
    }
}

/// <summary>A game as IGDB knows it. Its texts are English.</summary>
public record IgdbGame(
    long Id, List<string> Names, List<int> Years, string Url, string? Summary, string? Storyline, string? Genre,
    string? Developer, List<long> SteamIds, List<long> GogIds, string? CoverId, List<IgdbArtwork> Artworks,
    List<string> Screenshots)
{
    public string? CoverAddress => CoverId is null ? null : Address("cover_big_2x", CoverId);

    public IEnumerable<(string Full, string Preview)> Covers() =>
        Artworks.Where(a => a.Kind == IgdbArt.Cover).Select(a => a.ImageId).Prepend(CoverId).OfType<string>()
            .Select(id => (Address("cover_big_2x", id), Address("cover_big", id)));

    /// <summary>Key art first.</summary>
    public IEnumerable<(string Full, string Preview)> Banners() =>
        Artworks.Where(a => a.Kind is IgdbArt.KeyArt or IgdbArt.KeyArtWithLogo or IgdbArt.Artwork)
            .OrderBy(a => a.Kind == IgdbArt.KeyArt ? 0 : a.Kind == IgdbArt.KeyArtWithLogo ? 1 : 2)
            .Select(a => (Address("1080p", a.ImageId), Address("720p", a.ImageId)));

    // As PNG, for the transparency.
    public IEnumerable<string> Logos() =>
        Artworks.Where(a => a.Kind == IgdbArt.Logo).Select(a => Address("720p", a.ImageId, "png"));

    public IEnumerable<(string Full, string Preview)> Shots() =>
        Screenshots.Select(id => (Address("1080p", id), Address("screenshot_med_2x", id)));

    /// <summary>The banner Archieve takes by itself: key art without a logo, otherwise any other artwork.</summary>
    public string? BannerAddress =>
        (Artworks.FirstOrDefault(a => a.Kind == IgdbArt.KeyArt && a.IsLandscape)
            ?? Artworks.FirstOrDefault(a => a.Kind == IgdbArt.Artwork && a.IsLandscape)) is { } art
            ? Address("1080p", art.ImageId)
            : null;

    /// <summary>The logo Archieve takes by itself, in colour if there is one.</summary>
    public string? LogoAddress
    {
        get
        {
            var logos = Artworks.Where(a => a.Kind == IgdbArt.Logo).ToList();
            var logo = new[] { "color", "colour", "white", "black" }
                .Select(colour => logos.Find(a => a.Type.Contains(colour)))
                .FirstOrDefault(a => a is not null);
            return logo is null ? null : Address("720p", logo.ImageId, "png");
        }
    }

    // Pictures need no access, and it is never sent with them.
    private static string Address(string size, string id, string type = "jpg") =>
        $"https://images.igdb.com/igdb/image/upload/t_{size}/{id}.{type}";
}

/// <summary>
/// The Internet Game Database. Asked only once an admin has entered an access. Gives covers and pictures only for
/// entries of its own.
/// </summary>
public partial class Igdb(HttpClient http, IgdbSettings settings, IgdbTokens tokens, IgdbLimit limit, TimeProvider time)
    : ICoverSource, IArtSource, IDetailsSource
{
    private const string Games = "https://api.igdb.com/v4/games";
    private const string Fields = "fields name,slug,url,summary,storyline,first_release_date,release_dates.date,game_type,"
        + "version_parent,alternative_names.name,game_localizations.name,genres.name,involved_companies.developer,"
        + "involved_companies.company.name,external_games.external_game_source,external_games.uid,cover.image_id,"
        + "artworks.image_id,artworks.width,artworks.height,artworks.image_type.name,screenshots.image_id;";

    // DLC, mods, episodes, seasons, packs and updates are no games of their own.
    private static readonly long[] NoGames = [1, 5, 7, 12, 13, 14];

    // As Steam names them in German, so that the genre filter stays in one language.
    private static readonly Dictionary<string, string> Genres = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Adventure"] = "Abenteuer", ["Point-and-click"] = "Abenteuer", ["Visual Novel"] = "Abenteuer",
        ["Arcade"] = "Action", ["Fighting"] = "Action", ["Hack and slash/Beat 'em up"] = "Action",
        ["Platform"] = "Action", ["Shooter"] = "Action",
        ["Card & Board Game"] = "Gelegenheitsspiele", ["Pinball"] = "Gelegenheitsspiele",
        ["Puzzle"] = "Gelegenheitsspiele", ["Quiz/Trivia"] = "Gelegenheitsspiele",
        ["Indie"] = "Indie", ["Racing"] = "Rennspiele", ["Role-playing (RPG)"] = "Rollenspiel",
        ["Simulator"] = "Simulation", ["Sport"] = "Sportspiele",
        ["MOBA"] = "Strategie", ["Real Time Strategy (RTS)"] = "Strategie", ["Strategy"] = "Strategie",
        ["Tactical"] = "Strategie", ["Turn-based strategy (TBS)"] = "Strategie",
    };

    // Cover, banner and logo of a game are asked for one after the other.
    private (long Id, IgdbGame? Game)? _last;

    public string Name => "IGDB";
    public bool IsConfigured => settings.IsConfigured;

    /// <summary>Games with a similar title, without what is only a part or a version of another one.</summary>
    /// <exception cref="HttpRequestException">IGDB is unreachable or refuses the request.</exception>
    public async Task<List<IgdbGame>> SearchAsync(string title, CancellationToken ct)
    {
        // Quotes and backslashes would end the text within the query.
        var term = string.Concat(TitleMatch.Query(title).Select(c => c is '"' or '\\' || char.IsControl(c) ? ' ' : c)).Trim();
        if (term == "")
            return [];
        var answer = await QueryAsync($"search \"{term}\"; {Fields} limit 20;", ct);
        return [.. answer.Where(g => Value(g, "version_parent") is null && !NoGames.Contains(Number(g, "game_type") ?? 0))
            .Select(Read).OfType<IgdbGame>()];
    }

    /// <summary>Null if there is no such game.</summary>
    /// <exception cref="HttpRequestException">IGDB is unreachable or refuses the request.</exception>
    public async Task<IgdbGame?> ByIdAsync(long id, CancellationToken ct) =>
        (await QueryAsync($"{Fields} where id = {id};", ct)).Select(Read).FirstOrDefault(g => g is not null);

    /// <param name="slug">The name of the game in the address of its page.</param>
    /// <inheritdoc cref="ByIdAsync"/>
    public async Task<IgdbGame?> BySlugAsync(string slug, CancellationToken ct) =>
        IsSlug(slug)
            ? (await QueryAsync($"{Fields} where slug = \"{slug}\";", ct)).Select(Read).FirstOrDefault(g => g is not null)
            : null;

    public static bool IsSlug(string slug) => Slug().IsMatch(slug);

    public Task<byte[]?> PictureAsync(string address, CancellationToken ct) => http.GetPictureAsync(address, "igdb.com", ct);

    public Task<Cover?> FindAsync(Entry entry, CancellationToken ct) => OwnPictureAsync(entry, g => g.CoverAddress, ct);

    public Task<Cover?> FindBannerAsync(Entry entry, CancellationToken ct) => OwnPictureAsync(entry, g => g.BannerAddress, ct);

    public Task<Cover?> FindLogoAsync(Entry entry, CancellationToken ct) => OwnPictureAsync(entry, g => g.LogoAddress, ct);

    public async Task<GameDetails?> FindDetailsAsync(Game game, Candidate entry, CancellationToken ct)
    {
        if (new Entry(game.Title, entry.Source, null).IgdbId is { } own)
            return (entry.Igdb ??= await ByIdAsync(own, ct)) is { } known ? Details(known) : null;
        if (entry.Source == "")
            return null;
        var found = (await SearchAsync(game.Title, ct))
            .FirstOrDefault(g => GameEvidence.FitsTo(entry, game, null, g.Names, g.Years));
        return found is null ? null : Details(found);
    }

    public async Task<List<byte[]>> FindScreenshotsAsync(Candidate entry, bool former, CancellationToken ct)
    {
        if (StoreText.IdIn(entry.Source, "igdb") is not { } id)
            return [];
        var shots = (entry.Igdb ??= await ByIdAsync(id, ct))?.Shots() ?? [];
        return await http.GetPicturesAsync(shots.Select(s => s.Full), "igdb.com", ct);
    }

    /// <summary>Tries an access without touching the stored one.</summary>
    public async Task<IgdbAccess> TestAsync(IgdbConfig config, CancellationToken ct)
    {
        try
        {
            var (token, _) = await TokenAsync(config, ct);
            return await SendAsync(config, token, "fields id; limit 1;", ct) is null ? IgdbAccess.Refused : IgdbAccess.Accepted;
        }
        catch (IgdbRefusedException)
        {
            return IgdbAccess.Refused;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return IgdbAccess.Silent;
        }
    }

    private static GameDetails Details(IgdbGame game)
    {
        var source = $"igdb:{game.Id}";
        var summary = Html(game.Summary);
        var storyline = Html(game.Storyline);
        // The storyline may give away the plot, so only the writer gets it.
        List<SourceText> texts = summary is null && storyline is null
            ? []
            : [new SourceText(source, "en", null, summary, storyline is null ? null : summary + storyline)];
        return new GameDetails(source, game.Genre, game.Developer, game.Years.Count > 0 ? game.Years[0] : null, texts, null, game.Names);
    }

    private static string? Html(string? text) => string.IsNullOrWhiteSpace(text)
        ? null
        : string.Concat(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => $"<p>{WebUtility.HtmlEncode(line)}</p>"));

    private async Task<Cover?> OwnPictureAsync(Entry entry, Func<IgdbGame, string?> addressOf, CancellationToken ct)
    {
        if (entry.IgdbId is not { } id)
            return null;
        if (_last?.Id != id)
            _last = (id, await ByIdAsync(id, ct));
        return _last?.Game is { } game && addressOf(game) is { } address && await PictureAsync(address, ct) is { } picture
            ? new Cover($"igdb:{id}", picture)
            : null;
    }

    private async Task<List<JsonElement>> QueryAsync(string query, CancellationToken ct)
    {
        var config = settings.Current;
        if (!settings.IsConfigured)
            throw new HttpRequestException("IGDB is not set up.");
        try
        {
            var token = await tokens.GetAsync(config, () => TokenAsync(config, ct), ct);
            if (await SendAsync(config, token, query, ct) is { } answer)
                return answer;
            // Twitch may have ended the token early.
            tokens.Drop(token);
            token = await tokens.GetAsync(config, () => TokenAsync(config, ct), ct);
            return await SendAsync(config, token, query, ct) ?? throw new IgdbRefusedException();
        }
        catch (IgdbRefusedException)
        {
            settings.Refuse(config);
            throw;
        }
    }

    private async Task<(string Token, TimeSpan Lifetime)> TokenAsync(IgdbConfig config, CancellationToken ct)
    {
        // In the body, never in the address.
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = config.ClientId!,
            ["client_secret"] = config.ClientSecret!,
            ["grant_type"] = "client_credentials",
        });
        using var response = await http.PostAsync("https://id.twitch.tv/oauth2/token", form, ct);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new IgdbRefusedException();
        Check(response);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        // It goes into a header.
        if (Text(answer, "access_token") is not { Length: > 0 } token || token.Any(c => c is < '!' or > '~'))
            throw new JsonException("Twitch sent no token.");
        return (token, TimeSpan.FromSeconds(Math.Clamp(Number(answer, "expires_in") ?? 0, 0, 10_000_000)));
    }

    // Null if the token was not accepted.
    private async Task<List<JsonElement>?> SendAsync(IgdbConfig config, string token, string query, CancellationToken ct)
    {
        // Before the request, so that the wait does not count towards the timeout of the client.
        await limit.WaitAsync(ct);
        using var request = new HttpRequestMessage(HttpMethod.Post, Games) { Content = new StringContent(query) };
        request.Headers.TryAddWithoutValidation("Client-ID", config.ClientId);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return null;
        Check(response);
        var answer = await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return answer.ValueKind == JsonValueKind.Array
            ? [.. answer.EnumerateArray()]
            : throw new JsonException("IGDB sent no list.");
    }

    private void Check(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter is { } retry
            && (retry.Delta ?? retry.Date - time.GetUtcNow()) is { } wait)
            throw new RetryLaterException(response.StatusCode, wait);
        response.EnsureSuccessStatusCode();
    }

    // Every field may be missing.
    private static IgdbGame? Read(JsonElement game)
    {
        if (Number(game, "id") is not (> 0 and < 1_000_000_000_000 and var id))
            return null;

        var names = Items(game, "alternative_names").Concat(Items(game, "game_localizations"))
            .Select(n => Text(n, "name")).Prepend(Text(game, "name"))
            .OfType<string>()
            .Where(n => !string.IsNullOrWhiteSpace(n) && !n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            .Distinct().ToList();
        var years = Items(game, "release_dates").Select(d => Number(d, "date")).Prepend(Number(game, "first_release_date"))
            // Only dates that a year can be read from.
            .Where(s => s is >= -2_000_000_000 and <= 8_000_000_000)
            .Select(s => DateTimeOffset.FromUnixTimeSeconds(s!.Value).Year)
            .Distinct().ToList();

        var slug = Text(game, "slug");
        var url = Text(game, "url") is { } given && given.StartsWith("https://www.igdb.com/", StringComparison.Ordinal)
            ? given
            : slug is not null && IsSlug(slug) ? $"https://www.igdb.com/games/{slug}" : "https://www.igdb.com/";

        var external = Items(game, "external_games").ToList();
        List<long> IdsOf(long shop) => [.. external.Where(e => Number(e, "external_game_source") == shop)
            .Select(e => long.TryParse(Text(e, "uid"), out var number) && number is > 0 and < 1_000_000_000_000 ? number : 0)
            .Where(number => number > 0).Distinct()];

        var artworks = Items(game, "artworks")
            .Select(a =>
            {
                var (kind, type) = IgdbArtwork.Classify(Value(a, "image_type") is { } t ? Text(t, "name") : null);
                return ImageId(a) is { } image
                    ? new IgdbArtwork(image, Number(a, "width") ?? 0, Number(a, "height") ?? 0, kind, type)
                    : null;
            })
            .OfType<IgdbArtwork>().ToList();

        return new IgdbGame(
            id, names, years, url, Text(game, "summary"), Text(game, "storyline"),
            // "Indie" says the least, so any other genre goes first.
            Items(game, "genres").Select(g => Text(g, "name")).OfType<string>()
                .Select(n => Genres.GetValueOrDefault(n)).OfType<string>().OrderBy(n => n == "Indie").FirstOrDefault(),
            Items(game, "involved_companies")
                .Where(c => Value(c, "developer") is { ValueKind: JsonValueKind.True })
                .Select(c => Value(c, "company") is { } company ? Text(company, "name") : null)
                .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)),
            IdsOf(1), IdsOf(5),
            Value(game, "cover") is { } cover ? ImageId(cover) : null,
            artworks,
            [.. Items(game, "screenshots").Select(ImageId).OfType<string>()]);
    }

    private static JsonElement? Value(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            && value.ValueKind != JsonValueKind.Null
                ? value
                : null;

    private static string? Text(JsonElement element, string name) =>
        Value(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static long? Number(JsonElement element, string name) =>
        Value(element, name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var number) ? number : null;

    private static IEnumerable<JsonElement> Items(JsonElement element, string name) =>
        Value(element, name) is { ValueKind: JsonValueKind.Array } value ? value.EnumerateArray() : [];

    // It becomes part of an address.
    private static string? ImageId(JsonElement element) =>
        Text(element, "image_id") is { } id && PictureName().IsMatch(id) ? id : null;

    [GeneratedRegex(@"^[A-Za-z0-9_]+\z")]
    private static partial Regex PictureName();

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,200}\z")]
    private static partial Regex Slug();
}
