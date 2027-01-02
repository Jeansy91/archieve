using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Archieve.Server.Library;

public record Cover(string Source, byte[] Content);

/// <summary>A website that has covers. Sources are asked in the order of their registration.</summary>
public interface ICoverSource
{
    string Name { get; }
    bool IsConfigured => true;

    /// <summary>Looks for the cover of an entry, null if the website has none.</summary>
    /// <exception cref="HttpRequestException">The website is unreachable or refuses the request.</exception>
    Task<Cover?> FindAsync(Entry entry, CancellationToken ct);
}

/// <summary>A website that has banners and logos.</summary>
public interface IArtSource
{
    string Name { get; }
    bool IsConfigured => true;

    /// <summary>The picture of this kind for an entry, null if the website has none.</summary>
    /// <exception cref="HttpRequestException">The website is unreachable or refuses the request.</exception>
    Task<Cover?> FindBannerAsync(Entry entry, CancellationToken ct);

    /// <inheritdoc cref="FindBannerAsync"/>
    Task<Cover?> FindLogoAsync(Entry entry, CancellationToken ct);
}

/// <summary>Has portrait covers for nearly everything, old consoles included, but needs a free key.</summary>
public class SteamGridDb(HttpClient http, IConfiguration configuration, ILogger<SteamGridDb> logger) : ICoverSource, IArtSource
{
    // How many of the listed pictures are tried before there is none.
    private const int MaxTries = 5;

    private readonly string? _key = configuration["ARCHIEVE_STEAMGRIDDB_KEY"]?.Trim();

    private record Answer<T>(List<T>? Data);
    private record Game(long Id, string Name);
    public record Image(long Id, string? Thumb, string? Url);

    // Banner and logo of a game are asked for one after the other.
    private (Entry Entry, Game? Game)? _last;

    public string Name => "SteamGridDB";
    public bool IsConfigured => !string.IsNullOrEmpty(_key);

    public Task<Cover?> FindAsync(Entry entry, CancellationToken ct) => FirstAsync(GameMedia.CoverKind, entry, ct);

    public Task<Cover?> FindBannerAsync(Entry entry, CancellationToken ct) => FirstAsync(PictureStore.Banner, entry, ct);

    public Task<Cover?> FindLogoAsync(Entry entry, CancellationToken ct) => FirstAsync(PictureStore.Logo, entry, ct);

    /// <summary>The covers, banners or logos there are for an entry, best first.</summary>
    public Task<List<Image>> ImagesAsync(string kind, Entry entry, CancellationToken ct)
    {
        var (list, options) = kind switch
        {
            GameMedia.CoverKind => ("grids", "dimensions=600x900,342x482,660x930&types=static"),
            // No PNG: such banners are many times larger without looking better. Thumbnails are too small for the page.
            PictureStore.Banner => ("heroes", "dimensions=1920x620,3840x1240&mimes=image/jpeg,image/webp&types=static"),
            _ => ("logos", "mimes=image/png,image/webp&types=static"),
        };
        return ForGameAsync<Image>(list, options + "&nsfw=false&humor=false", entry, ct);
    }

    /// <summary>What is downloaded. For covers the thumbnail is large enough for a tile and a fraction of the size.</summary>
    public static string? FullOf(string kind, Image image) => kind == GameMedia.CoverKind ? image.Thumb : image.Url;

    public Task<byte[]?> PictureAsync(string address, CancellationToken ct) => http.GetPictureAsync(address, "steamgriddb.com", ct);

    private async Task<Cover?> FirstAsync(string kind, Entry entry, CancellationToken ct)
    {
        var images = await ImagesAsync(kind, entry, ct);
        var listed = images.Select(i => (i.Id, Address: FullOf(kind, i) ?? "")).Where(i => i.Address.Length > 0);
        foreach (var (id, address) in listed.Take(MaxTries))
        {
            if (await PictureAsync(address, ct) is { } picture && PictureStore.IsUsable(picture))
                return new Cover($"steamgriddb:{id}", picture);
            logger.LogInformation(
                "Skipped {Kind} {Image} of SteamGridDB for {Title}: missing, far too large or no usable picture.", kind, id, entry.Title);
        }
        return null;
    }

    // By the Steam id where there is one, otherwise by what the entry or the game is called.
    private async Task<List<T>> ForGameAsync<T>(string kind, string options, Entry entry, CancellationToken ct)
    {
        if (entry.SteamId is { } app && await GetAsync<T>($"{kind}/steam/{app}?{options}", ct) is { Count: > 0 } found)
            return found;
        return await SearchAsync(entry, ct) is { } game ? await GetAsync<T>($"{kind}/game/{game.Id}?{options}", ct) : [];
    }

    private async Task<Game?> SearchAsync(Entry entry, CancellationToken ct)
    {
        if (_last is { } last && last.Entry == entry)
            return last.Game;
        Game? game = null;
        if (entry.Name is { } name)
            game = (await AutocompleteAsync(name, ct)).FirstOrDefault(g => TitleMatch.IsSame(name, g.Name));
        game ??= TitleMatch.Best(entry.Title, await AutocompleteAsync(entry.Title, ct), g => g.Name);
        _last = (entry, game);
        return game;
    }

    private Task<List<Game>> AutocompleteAsync(string title, CancellationToken ct) =>
        GetAsync<Game>($"search/autocomplete/{Uri.EscapeDataString(TitleMatch.Query(title))}", ct);

    private async Task<List<T>> GetAsync<T>(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.steamgriddb.com/api/v2/" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _key);
        using var response = await http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return [];
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Answer<T>>(ct))?.Data ?? [];
    }
}

/// <summary>A game as GOG lists it.</summary>
public record GogProduct(
    string Id, string Title, string? Slug, string? Cover, string? Genre, string? Developer, string? ReleaseDate,
    StorePrice? Price = null);

/// <summary>What a shop asks for a game, 0 is free.</summary>
/// <remarks>Read from loose JSON: a price in an odd form must not break what else the shop says.</remarks>
public record StorePrice(long Cents, string? Currency)
{
    private const long MaxCents = 100_000_000;

    /// <summary>Steam's "price_overview", which has cents.</summary>
    public static StorePrice? OfSteam(JsonElement? overview) =>
        overview is { ValueKind: JsonValueKind.Object } price
        && price.TryGetProperty("final", out var final) && final.ValueKind == JsonValueKind.Number
        && final.TryGetInt64(out var cents) && cents is >= 0 and <= MaxCents
            ? new StorePrice(cents, TextOf(price, "currency"))
            : null;

    /// <summary>GOG's "price", whose "finalMoney" has a text such as "9.99".</summary>
    public static StorePrice? OfGog(JsonElement? price) =>
        price is { ValueKind: JsonValueKind.Object } known
        && known.TryGetProperty("finalMoney", out var money) && money.ValueKind == JsonValueKind.Object
        && decimal.TryParse(TextOf(money, "amount"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount)
        && amount <= MaxCents / 100
            ? new StorePrice((long)Math.Round(amount * 100), TextOf(money, "currency"))
            : null;

    private static string? TextOf(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Loads the portrait picture of an entry that is not a game of the library.</summary>
public static class ShopPicture
{
    /// <summary>Loads only from the picture hosts of the shops, never from an address a caller names.</summary>
    /// <param name="listed">The picture as the shop names it, if known.</param>
    /// <returns>Null if there is none or the shop did not answer.</returns>
    public static async Task<byte[]?> LoadAsync(
        string source, string? listed, SteamStore steam, GogCatalog gog, Igdb igdb, CancellationToken ct)
    {
        var entry = new Entry("", source, null);
        byte[]? picture = null;
        try
        {
            if (entry.SteamId is { } app)
                picture = await steam.PictureAsync(SteamStore.CoverAddress(app), ct)
                    ?? (listed is null ? null : await steam.PictureAsync(listed, ct));
            else if (entry.GogId is not null && listed is not null)
                picture = await gog.PictureAsync(listed, ct);
            else if (entry.IgdbId is not null && listed is not null)
                picture = await igdb.PictureAsync(listed, ct);
        }
        catch (Exception e) when (e is HttpRequestException || e is TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
        return picture is null || PictureStore.TypeOf(picture) is null ? null : picture;
    }
}

/// <summary>The catalogue behind the GOG shop. Public, but GOG does not document it.</summary>
public partial class GogCatalog(HttpClient http) : ICoverSource
{
    private record Answer(List<Product>? Products);
    private record Product(
        string Id, string Title, string? Slug, string? CoverVertical, List<Genre>? Genres, List<string>? Developers, string? ReleaseDate,
        JsonElement? Price);
    private record Genre(string Name);

    public string Name => "GOG";

    // Only for entries of this shop. The catalogue cannot be asked by id.
    public async Task<Cover?> FindAsync(Entry entry, CancellationToken ct) =>
        await CoverAddressAsync(entry, ct) is { } address && await PictureAsync(address, ct) is { } picture
            ? new Cover($"gog:{entry.GogId}", picture)
            : null;

    public async Task<string?> CoverAddressAsync(Entry entry, CancellationToken ct) =>
        entry.GogId is { } id
            ? (await ProductsAsync(entry.Name ?? entry.Title, ct)).FirstOrDefault(p => p.Id == id)?.Cover
            : null;

    public async Task<List<GogProduct>> ProductsAsync(string title, CancellationToken ct)
    {
        var term = Uri.EscapeDataString(TitleMatch.Query(title));
        using var response = await http.GetAsync(
            $"https://catalog.gog.com/v1/catalog?limit=20&query=like:{term}&order=desc:score&productType=in:game,pack"
            + "&countryCode=DE&locale=de-DE&currencyCode=EUR", ct);
        // The catalogue refuses a few harmless search terms, while others work. That says nothing about the next one.
        if (response.StatusCode == HttpStatusCode.BadRequest)
            return [];
        response.EnsureSuccessStatusCode();
        var answer = await response.Content.ReadFromJsonAsync<Answer>(ct);
        return [.. (answer?.Products ?? []).Select(p => new GogProduct(
            p.Id, p.Title, p.Slug, p.CoverVertical, p.Genres?.FirstOrDefault()?.Name, p.Developers?.FirstOrDefault(), p.ReleaseDate,
            StorePrice.OfGog(p.Price)))];
    }
}

/// <summary>The search behind the Steam shop. Public, but Valve does not document it.</summary>
public partial class SteamStore(HttpClient http, SteamLimit limit) : ICoverSource, IArtSource
{
    private record Answer(List<SteamApp>? Items);

    public string Name => "Steam";

    public async Task<Cover?> FindAsync(Entry entry, CancellationToken ct)
    {
        if (entry.SteamId is not { } app)
            return null;
        var picture = await http.GetPictureAsync(CoverAddress(app), "steamstatic.com", ct);
        // Newer games keep the portrait cover at an address nobody can guess. The wide picture is listed.
        if (picture is null && (await PageAsync(app, "german", ct))?.HeaderImage is { } header)
            picture = await http.GetPictureAsync(header, "steamstatic.com", ct);
        return picture is null ? null : new Cover($"steam:{app}", picture);
    }

    public static string CoverAddress(long app) => ArtAddress(app, "library_600x900.jpg");

    public static string BannerAddress(long app) => ArtAddress(app, "library_hero.jpg");

    public static string LogoAddress(long app) => ArtAddress(app, "logo.png");

    private static string ArtAddress(long app, string file) =>
        $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{app}/{file}";

    public Task<Cover?> FindBannerAsync(Entry entry, CancellationToken ct) => FindArtAsync(entry, BannerAddress, ct);

    public Task<Cover?> FindLogoAsync(Entry entry, CancellationToken ct) => FindArtAsync(entry, LogoAddress, ct);

    // Newer games keep these at addresses nobody can guess. Then the next source has to help.
    private async Task<Cover?> FindArtAsync(Entry entry, Func<long, string> address, CancellationToken ct) =>
        entry.SteamId is { } app && await PictureAsync(address(app), ct) is { } picture
            ? new Cover(entry.Source!, picture)
            : null;

    public async Task<List<SteamApp>> SearchAsync(string title, CancellationToken ct)
    {
        var term = Uri.EscapeDataString(TitleMatch.Query(title));
        await limit.WaitAsync(ct);
        var answer = await http.GetFromJsonAsync<Answer>(
            $"https://store.steampowered.com/api/storesearch/?term={term}&l=german&cc=DE", ct);
        return answer?.Items ?? [];
    }

    /// <summary>The prices of many games in one request.</summary>
    /// <returns>Only the games Steam answered about, null for a price it does not name.</returns>
    public async Task<Dictionary<long, StorePrice?>?> PricesAsync(IReadOnlyCollection<long> apps, CancellationToken ct)
    {
        await limit.WaitAsync(ct);
        var answer = await http.GetFromJsonAsync<Dictionary<string, JsonElement>>(
            $"https://store.steampowered.com/api/appdetails?appids={string.Join(',', apps)}&filters=price_overview&cc=DE", ct);
        if (answer is null)
            return null;
        var prices = new Dictionary<long, StorePrice?>();
        foreach (var app in apps)
        {
            if (!answer.TryGetValue($"{app}", out var entry) || entry.ValueKind != JsonValueKind.Object
                || !entry.TryGetProperty("data", out var data))
                continue;
            // For free games "data" is an empty array.
            prices[app] = data.ValueKind == JsonValueKind.Object
                && data.TryGetProperty("price_overview", out var price)
                    ? StorePrice.OfSteam(price)
                    : null;
        }
        return prices;
    }
}

public record SteamApp(long Id, string Name);

public static class PictureDownload
{
    // Larger ones are not even loaded.
    private const long MaxDownload = 50_000_000;

    // For the body: the timeout of the client ends with the headers.
    private static readonly TimeSpan BodyTimeout = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Only loads from the expected site. An answer must not send the server anywhere else. A picture over
    /// <see cref="PictureStore.MaxBytes"/> is made smaller. Null if there is no picture, which includes one that is too
    /// large to load or cannot be made small enough.
    /// </summary>
    public static async Task<byte[]?> GetPictureAsync(this HttpClient http, string address, string site, CancellationToken ct)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(BodyTimeout);
            try
            {
                await response.Content.LoadIntoBufferAsync(MaxDownload, limit.Token);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                // Callers take this for an outage, as with the timeout of the client.
                throw new TaskCanceledException("The picture took too long to load.", new TimeoutException(e.Message, e));
            }
            var content = await response.Content.ReadAsByteArrayAsync(ct);
            return content.LongLength <= PictureStore.MaxBytes ? content : await PictureScaler.ShrinkAsync(content, ct);
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
        {
            return null;
        }
    }

    /// <summary>The first few pictures, empty where one cannot be loaded, so that each keeps its place.</summary>
    public static async Task<List<byte[]>> GetPicturesAsync(
        this HttpClient http, IEnumerable<string> addresses, string site, CancellationToken ct)
    {
        const int max = 4;
        var pictures = new List<byte[]>();
        foreach (var address in addresses.Take(max))
            pictures.Add(await http.GetPictureAsync(address, site, ct) ?? []);
        return pictures;
    }
}
