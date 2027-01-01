using System.Net;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <param name="Pictures">The first one is the large picture of the game's page.</param>
public record GameDetails(
    string Source, string? Description, string? Genre, string? Developer, int? Year, List<byte[]> Pictures);

/// <summary>A website that describes games.</summary>
public interface IDetailsSource
{
    string Name { get; }

    /// <exception cref="HttpRequestException">The website is unreachable or refuses the request.</exception>
    Task<GameDetails?> FindDetailsAsync(string title, CancellationToken ct);
}

public partial class SteamStore
{
    private record PageAnswer(PageData? Data);
    private record PageData(
        [property: JsonPropertyName("short_description")] string? ShortDescription,
        List<PageGenre>? Genres,
        List<string>? Developers,
        [property: JsonPropertyName("release_date")] PageDate? ReleaseDate,
        List<PageScreenshot>? Screenshots);
    private record PageGenre(string Description);
    private record PageDate(string? Date);
    private record PageScreenshot(
        [property: JsonPropertyName("path_thumbnail")] string Thumbnail,
        [property: JsonPropertyName("path_full")] string Full);

    public async Task<GameDetails?> FindDetailsAsync(string title, CancellationToken ct)
    {
        if (await SearchAsync(title, ct) is not { } app)
            return null;
        var answer = await http.GetFromJsonAsync<Dictionary<string, PageAnswer>>(
            $"https://store.steampowered.com/api/appdetails?appids={app.Id}&l=german&cc=DE", ct);
        if (answer?.Values.FirstOrDefault()?.Data is not { } data)
            return null;

        var shots = data.Screenshots ?? [];
        return new GameDetails(
            $"steam:{app.Id}",
            PlainText.From(data.ShortDescription),
            data.Genres?.FirstOrDefault()?.Description,
            data.Developers?.FirstOrDefault(),
            PlainText.YearIn(data.ReleaseDate?.Date),
            await http.GetPicturesAsync(shots.Select((s, i) => i == 0 ? s.Full : s.Thumbnail), "steamstatic.com", ct));
    }
}

public partial class GogCatalog
{
    private record PageAnswer(PageText? Description, List<PageScreenshot>? Screenshots);
    private record PageText(string? Lead, string? Full);
    private record PageScreenshot([property: JsonPropertyName("formatted_images")] List<PageImage>? Images);
    private record PageImage(
        [property: JsonPropertyName("formatter_name")] string Format,
        [property: JsonPropertyName("image_url")] string Address);

    public async Task<GameDetails?> FindDetailsAsync(string title, CancellationToken ct)
    {
        if (await SearchAsync(title, ct) is not { } product)
            return null;
        var page = await http.GetFromJsonAsync<PageAnswer>(
            $"https://api.gog.com/products/{product.Id}?expand=description,screenshots&locale=de-DE", ct);

        // "ggvgl_2x" is the largest format that GOG lists, "ggvgm_2x" the one below. Addresses come without "https:".
        var shots = (page?.Screenshots ?? []).Select((s, i) =>
            (s.Images?.FirstOrDefault(f => f.Format == (i == 0 ? "ggvgl_2x" : "ggvgm_2x")) ?? s.Images?.LastOrDefault())?.Address);
        return new GameDetails(
            $"gog:{product.Id}",
            PlainText.From(page?.Description?.Lead) ?? PlainText.From(page?.Description?.Full),
            product.Genres?.FirstOrDefault()?.Name,
            product.Developers?.FirstOrDefault(),
            PlainText.YearIn(product.ReleaseDate),
            await http.GetPicturesAsync(
                shots.OfType<string>().Select(a => a.StartsWith("//", StringComparison.Ordinal) ? "https:" + a : a),
                "gog-statics.com", ct));
    }
}

public static partial class PlainText
{
    private const int MaxLength = 700;

    /// <summary>The text of a piece of HTML, shortened to whole sentences. Null if nothing is left.</summary>
    public static string? From(string? html)
    {
        var text = WebUtility.HtmlDecode(Tags().Replace(Inline().Replace(html ?? "", ""), " "));
        text = Spaces().Replace(text, " ").Trim();
        if (text.Length > MaxLength)
        {
            var end = text.LastIndexOfAny(['.', '!', '?'], MaxLength - 1);
            text = end > MaxLength / 3 ? text[..(end + 1)] : text[..(MaxLength - 1)].TrimEnd() + "…";
        }
        return text.Length == 0 ? null : text;
    }

    public static int? YearIn(string? date) =>
        Year().Match(date ?? "") is { Success: true } match ? int.Parse(match.Value) : null;

    // These stand inside a sentence, all others separate words.
    [GeneratedRegex("</?(a|b|em|i|span|strong|u)\\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex Inline();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tags();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\b(19|20)\d\d\b")]
    private static partial Regex Year();
}
