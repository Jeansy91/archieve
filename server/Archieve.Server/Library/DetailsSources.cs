using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <param name="Description">Markdown.</param>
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
            StoreText.ToMarkdown(data.ShortDescription),
            data.Genres?.FirstOrDefault()?.Description,
            data.Developers?.FirstOrDefault(),
            StoreText.YearIn(data.ReleaseDate?.Date),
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
            StoreText.ToMarkdown(page?.Description?.Lead) ?? StoreText.ToMarkdown(page?.Description?.Full),
            product.Genres?.FirstOrDefault()?.Name,
            product.Developers?.FirstOrDefault(),
            StoreText.YearIn(product.ReleaseDate),
            await http.GetPicturesAsync(
                shots.OfType<string>().Select(a => a.StartsWith("//", StringComparison.Ordinal) ? "https:" + a : a),
                "gog-statics.com", ct));
    }
}

public static partial class StoreText
{
    private const int MaxLength = 700;
    private const string Item = "- ";
    private const string Heading = "### ";

    /// <summary>
    /// A piece of HTML as Markdown with its paragraphs, lists and headings, shortened to whole sentences.
    /// Null if nothing is left.
    /// </summary>
    public static string? ToMarkdown(string? html)
    {
        var result = new StringBuilder();
        var last = "";
        foreach (var (prefix, text) in Blocks(html ?? ""))
        {
            var gap = result.Length == 0 ? "" : prefix == Item && last == Item ? "\n" : "\n\n";
            var room = MaxLength - result.Length - gap.Length - prefix.Length;
            if (text.Length > room && result.Length > MaxLength / 3)
                break;
            result.Append(gap).Append(prefix).Append(Escape(Shorten(text, Math.Max(room, 1))));
            last = prefix;
            if (text.Length > room)
                break;
        }
        return result.Length == 0 ? null : result.ToString();
    }

    public static int? YearIn(string? date) =>
        Year().Match(date ?? "") is { Success: true } match ? int.Parse(match.Value) : null;

    private static IEnumerable<(string Prefix, string Text)> Blocks(string html)
    {
        var (prefix, start) = ("", 0);
        foreach (var tag in BlockTags().Matches(html).Append(null))
        {
            var inner = AnyTag().Replace(html[start..(tag?.Index ?? html.Length)], "");
            var text = Spaces().Replace(WebUtility.HtmlDecode(inner), " ").Trim();
            if (text.Length > 0)
            {
                yield return (prefix, text);
                prefix = "";
            }
            if (tag is null)
                yield break;
            start = tag.Index + tag.Length;
            var name = tag.Groups["name"].Value.ToLowerInvariant();
            if (name == "li" || name[0] == 'h' && name != "hr")
                prefix = tag.Value[1] == '/' ? "" : name == "li" ? Item : Heading;
        }
    }

    private static string Shorten(string text, int max)
    {
        if (text.Length <= max)
            return text;
        var end = text.LastIndexOfAny(['.', '!', '?'], max - 1);
        return end > max / 3 ? text[..(end + 1)] : text[..(max - 1)].TrimEnd() + "…";
    }

    // The store meant these characters as they are, not as Markdown.
    private static string Escape(string text) => LineStart().Replace(Special().Replace(text, @"\$0"), @"$1\$2");

    [GeneratedRegex(@"</?(?<name>p|br|div|ul|ol|li|h[1-6]|hr|table|tr|td|th|blockquote|section|img|video)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTags();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex AnyTag();

    [GeneratedRegex(@"[\\`*_\[\]<~]|&(?=#?\w+;)")]
    private static partial Regex Special();

    [GeneratedRegex(@"^(\d*)([-+#>=.)])")]
    private static partial Regex LineStart();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"\b(19|20)\d\d\b")]
    private static partial Regex Year();
}
