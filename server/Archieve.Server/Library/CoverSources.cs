using System.Net;
using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace Archieve.Server.Library;

public record Cover(string Source, byte[] Content);

/// <summary>A website that has covers. Sources are asked in the order of their registration.</summary>
public interface ICoverSource
{
    string Name { get; }
    bool IsConfigured => true;

    /// <exception cref="HttpRequestException">The website is unreachable or refuses the request.</exception>
    Task<Cover?> FindAsync(string title, CancellationToken ct);
}

/// <summary>A website that has banners and logos.</summary>
public interface IArtSource
{
    string Name { get; }
    bool IsConfigured => true;

    /// <param name="details">See <see cref="Data.Game.DetailsSource"/>.</param>
    /// <exception cref="HttpRequestException">The website is unreachable or refuses the request.</exception>
    Task<Cover?> FindBannerAsync(string title, string? details, CancellationToken ct);

    /// <inheritdoc cref="FindBannerAsync"/>
    Task<Cover?> FindLogoAsync(string title, string? details, CancellationToken ct);
}

/// <summary>Has portrait covers for nearly everything, old consoles included, but needs a free key.</summary>
public class SteamGridDb(HttpClient http, IConfiguration configuration) : ICoverSource, IArtSource
{
    private readonly string? _key = configuration["ARCHIEVE_STEAMGRIDDB_KEY"]?.Trim();

    private record Answer<T>(List<T>? Data);
    private record Game(long Id, string Name);
    private record Grid(long Id, string Thumb);
    private record Art(long Id, string Url);

    // Banner and logo of a game are asked for one after the other.
    private (string Title, Game? Game)? _last;

    public string Name => "SteamGridDB";
    public bool IsConfigured => !string.IsNullOrEmpty(_key);

    public async Task<Cover?> FindAsync(string title, CancellationToken ct)
    {
        if (await SearchAsync(title, ct) is not { } game)
            return null;
        // The thumbnail is large enough for a tile and a fraction of the full picture's size.
        var grids = await GetAsync<Grid>(
            $"grids/game/{game.Id}?dimensions=600x900,342x482,660x930&types=static&nsfw=false&humor=false", ct);
        return grids.Count > 0 && await http.GetPictureAsync(grids[0].Thumb, "steamgriddb.com", ct) is { } picture
            ? new Cover($"steamgriddb:{grids[0].Id}", picture)
            : null;
    }

    public Task<Cover?> FindBannerAsync(string title, string? details, CancellationToken ct) =>
        // The full picture of a banner can have more than 10 MB, its thumbnail is too small for the page.
        FindArtAsync("heroes", "dimensions=1920x620,3840x1240&mimes=image/jpeg,image/webp&types=static", title, ct);

    public Task<Cover?> FindLogoAsync(string title, string? details, CancellationToken ct) =>
        FindArtAsync("logos", "mimes=image/png,image/webp&types=static", title, ct);

    private async Task<Cover?> FindArtAsync(string kind, string options, string title, CancellationToken ct)
    {
        if (await SearchAsync(title, ct) is not { } game)
            return null;
        var art = await GetAsync<Art>($"{kind}/game/{game.Id}?{options}&nsfw=false&humor=false", ct);
        return art.Count > 0 && await http.GetPictureAsync(art[0].Url, "steamgriddb.com", ct) is { } picture
            ? new Cover($"steamgriddb:{art[0].Id}", picture)
            : null;
    }

    private async Task<Game?> SearchAsync(string title, CancellationToken ct)
    {
        if (_last?.Title != title)
        {
            var games = await GetAsync<Game>($"search/autocomplete/{Uri.EscapeDataString(TitleMatch.SearchTerm(title))}", ct);
            _last = (title, TitleMatch.Best(title, games, g => g.Name));
        }
        return _last.Value.Game;
    }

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

/// <summary>The catalogue behind the GOG shop. Public, but GOG does not document it.</summary>
public partial class GogCatalog(HttpClient http) : ICoverSource, IDetailsSource
{
    private record Answer(List<Product>? Products);
    private record Product(
        string Id, string Title, string? CoverVertical, List<Genre>? Genres, List<string>? Developers, string? ReleaseDate);
    private record Genre(string Name);

    public string Name => "GOG";

    public async Task<Cover?> FindAsync(string title, CancellationToken ct) =>
        await SearchAsync(title, ct) is { CoverVertical: { } address } product
        && await http.GetPictureAsync(address, "gog-statics.com", ct) is { } picture
            ? new Cover($"gog:{product.Id}", picture)
            : null;

    private async Task<Product?> SearchAsync(string title, CancellationToken ct)
    {
        var term = Uri.EscapeDataString(TitleMatch.SearchTerm(title));
        var answer = await http.GetFromJsonAsync<Answer>(
            $"https://catalog.gog.com/v1/catalog?limit=20&query=like:{term}&order=desc:score&productType=in:game,pack"
            + "&countryCode=DE&locale=de-DE&currencyCode=EUR", ct);
        return TitleMatch.Best(title, answer?.Products ?? [], p => p.Title);
    }
}

/// <summary>The search behind the Steam shop. Public, but Valve does not document it.</summary>
public partial class SteamStore(HttpClient http) : ICoverSource, IDetailsSource, IArtSource
{
    private record Answer(List<App>? Items);
    private record App(long Id, string Name);
    private record Details(DetailsData? Data);
    private record DetailsData([property: JsonPropertyName("header_image")] string? HeaderImage);

    public string Name => "Steam";

    public async Task<Cover?> FindAsync(string title, CancellationToken ct)
    {
        if (await SearchAsync(title, ct) is not { } app)
            return null;

        var picture = await http.GetPictureAsync(
            $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{app.Id}/library_600x900.jpg",
            "steamstatic.com", ct);
        if (picture is null)
        {
            // Newer games keep the portrait cover at an address nobody can guess. The wide picture is listed.
            var details = await http.GetFromJsonAsync<Dictionary<string, Details>>(
                $"https://store.steampowered.com/api/appdetails?appids={app.Id}&filters=basic", ct);
            if (details?.Values.FirstOrDefault()?.Data?.HeaderImage is { } header)
                picture = await http.GetPictureAsync(header, "steamstatic.com", ct);
        }
        return picture is null ? null : new Cover($"steam:{app.Id}", picture);
    }

    public Task<Cover?> FindBannerAsync(string title, string? details, CancellationToken ct) => FindArtAsync(details, "library_hero.jpg", ct);

    public Task<Cover?> FindLogoAsync(string title, string? details, CancellationToken ct) => FindArtAsync(details, "logo.png", ct);

    // Newer games keep these at addresses nobody can guess. Then the next source has to help.
    private async Task<Cover?> FindArtAsync(string? details, string file, CancellationToken ct) =>
        details?.Split(':') is ["steam", var id] && long.TryParse(id, out var app)
        && await http.GetPictureAsync(
            $"https://shared.akamai.steamstatic.com/store_item_assets/steam/apps/{app}/{file}", "steamstatic.com", ct) is { } picture
            ? new Cover(details, picture)
            : null;

    private async Task<App?> SearchAsync(string title, CancellationToken ct)
    {
        var term = Uri.EscapeDataString(TitleMatch.SearchTerm(title));
        var answer = await http.GetFromJsonAsync<Answer>(
            $"https://store.steampowered.com/api/storesearch/?term={term}&l=german&cc=DE", ct);
        return TitleMatch.Best(title, answer?.Items ?? [], a => a.Name);
    }
}

public static class PictureDownload
{
    /// <summary>Only loads from the expected site. An answer must not send the server anywhere else.</summary>
    public static async Task<byte[]?> GetPictureAsync(this HttpClient http, string address, string site, CancellationToken ct)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !uri.Host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase))
            return null;
        using var response = await http.GetAsync(uri, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>The first few pictures that can be loaded.</summary>
    public static async Task<List<byte[]>> GetPicturesAsync(
        this HttpClient http, IEnumerable<string> addresses, string site, CancellationToken ct)
    {
        const int max = 4;
        var pictures = new List<byte[]>();
        foreach (var address in addresses.Take(max))
            if (await http.GetPictureAsync(address, site, ct) is { } picture)
                pictures.Add(picture);
        return pictures;
    }
}
