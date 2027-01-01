using System.Net;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>A text about a game as a source has it, not cleaned up.</summary>
/// <param name="Source">For example "steam:400" or "wikipedia:de:Portal".</param>
/// <param name="Language">"de" or "en".</param>
/// <param name="Summary">A short introduction as HTML.</param>
/// <param name="Text">The long text as HTML.</param>
/// <param name="Full">A longer one as HTML, only as material for the writer. Null if that is <paramref name="Text"/>.</param>
public record SourceText(string Source, string Language, string? Summary, string? Text, string? Full = null);

/// <param name="Pictures">The first one is the large picture of the game's page.</param>
/// <param name="Claim">How Wikidata knows this game, for example "P1733=400".</param>
/// <param name="Names">What the shop calls the game, in German and English.</param>
/// <param name="Former">The German description as Archieve made it before, to recognise texts that nobody edited.</param>
public record GameDetails(
    string Source, string? Genre, string? Developer, int? Year, List<byte[]> Pictures, List<SourceText> Texts, string? Claim,
    string? Former = null, List<string>? Names = null);

/// <summary>A website that describes games.</summary>
public interface IDetailsSource
{
    string Name { get; }

    /// <param name="known">Sources the game is known at, such as "steam:400 gog:9". Without one it is searched by title.</param>
    /// <exception cref="HttpRequestException">The website is unreachable or refuses the request.</exception>
    Task<GameDetails?> FindDetailsAsync(string title, string? known, bool withPictures, CancellationToken ct);
}

public partial class SteamStore
{
    private record PageAnswer(PageData? Data);
    private record PageData(
        string? Name,
        [property: JsonPropertyName("short_description")] string? ShortDescription,
        [property: JsonPropertyName("about_the_game")] string? About,
        List<PageGenre>? Genres,
        List<string>? Developers,
        [property: JsonPropertyName("release_date")] PageDate? ReleaseDate,
        List<PageScreenshot>? Screenshots);
    private record PageGenre(string Description);
    private record PageDate(string? Date);
    private record PageScreenshot(
        [property: JsonPropertyName("path_thumbnail")] string Thumbnail,
        [property: JsonPropertyName("path_full")] string Full);

    public async Task<GameDetails?> FindDetailsAsync(string title, string? known, bool withPictures, CancellationToken ct)
    {
        var id = StoreText.IdIn(known, "steam") ?? (await SearchAsync(title, ct))?.Id;
        if (id is null || await PageAsync(id.Value, "german", ct) is not { } data)
            return null;
        var english = await PageAsync(id.Value, "english", ct);

        var source = $"steam:{id}";
        var shots = data.Screenshots ?? [];
        return new GameDetails(
            source,
            data.Genres?.FirstOrDefault()?.Description,
            data.Developers?.FirstOrDefault(),
            StoreText.YearIn(data.ReleaseDate?.Date),
            withPictures
                ? await http.GetPicturesAsync(shots.Select((s, i) => i == 0 ? s.Full : s.Thumbnail), "steamstatic.com", ct)
                : [],
            StoreText.Texts(source, (data.ShortDescription, data.About), (english?.ShortDescription, english?.About)),
            $"P1733={id}",
            StoreText.Former(data.ShortDescription),
            [.. new[] { data.Name, english?.Name }.OfType<string>()]);
    }

    private async Task<PageData?> PageAsync(long id, string language, CancellationToken ct)
    {
        var answer = await http.GetFromJsonAsync<Dictionary<string, PageAnswer>>(
            $"https://store.steampowered.com/api/appdetails?appids={id}&l={language}&cc=DE", ct);
        return answer?.Values.FirstOrDefault()?.Data;
    }
}

public partial class GogCatalog
{
    private record PageAnswer(
        string? Title, [property: JsonPropertyName("release_date")] string? ReleaseDate,
        string? Slug, PageText? Description, List<PageScreenshot>? Screenshots);
    private record PageText(string? Lead, string? Full);
    private record PageScreenshot([property: JsonPropertyName("formatted_images")] List<PageImage>? Images);
    private record PageImage(
        [property: JsonPropertyName("formatter_name")] string Format,
        [property: JsonPropertyName("image_url")] string Address);

    public async Task<GameDetails?> FindDetailsAsync(string title, string? known, bool withPictures, CancellationToken ct)
    {
        var id = StoreText.IdIn(known, "gog")?.ToString();
        // Only the search knows genre and developer. A known game has them already.
        var product = id is null ? await SearchAsync(title, ct) : null;
        id ??= product?.Id;
        if (id is null)
            return null;
        var page = await PageAsync(id, "description,screenshots", "de-DE", ct);
        var english = await PageAsync(id, "description", "en-US", ct);
        if (page is null && english is null)
            return null;

        // "ggvgl_2x" is the largest format that GOG lists, "ggvgm_2x" the one below. Addresses come without "https:".
        var shots = (page?.Screenshots ?? []).Select((s, i) =>
            (s.Images?.FirstOrDefault(f => f.Format == (i == 0 ? "ggvgl_2x" : "ggvgm_2x")) ?? s.Images?.LastOrDefault())?.Address);
        var source = $"gog:{id}";
        var slug = page?.Slug ?? english?.Slug;
        return new GameDetails(
            source,
            product?.Genres?.FirstOrDefault()?.Name,
            product?.Developers?.FirstOrDefault(),
            StoreText.YearIn(product?.ReleaseDate ?? page?.ReleaseDate ?? english?.ReleaseDate),
            withPictures
                ? await http.GetPicturesAsync(
                    shots.OfType<string>().Select(a => a.StartsWith("//", StringComparison.Ordinal) ? "https:" + a : a),
                    "gog-statics.com", ct)
                : [],
            StoreText.Texts(source, Long(page), Long(english)),
            // Wikidata stores the address of the shop page, not the number.
            string.IsNullOrEmpty(slug) ? null : $"P2725=game/{slug}",
            StoreText.Former(page?.Description?.Lead) ?? StoreText.Former(page?.Description?.Full),
            [.. new[] { product?.Title, page?.Title, english?.Title }.OfType<string>()]);

        // The lead is a shortened copy of the full text.
        static (string?, string?) Long(PageAnswer? page) =>
            (null, string.IsNullOrWhiteSpace(page?.Description?.Full) ? page?.Description?.Lead : page.Description.Full);
    }

    private async Task<PageAnswer?> PageAsync(string id, string expand, string locale, CancellationToken ct)
    {
        try
        {
            return await http.GetFromJsonAsync<PageAnswer>($"https://api.gog.com/products/{id}?expand={expand}&locale={locale}", ct);
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }
}

public static partial class StoreText
{
    private const int MaxLength = 700;
    private const int MaxFallbackLength = 2000;
    private const int MaxPlainLength = 12_000;
    private const string Item = "- ";
    private const string Heading = "### ";

    /// <summary>
    /// A piece of HTML as Markdown with its paragraphs, lists and headings, shortened to whole sentences.
    /// Null if nothing is left.
    /// </summary>
    public static string? ToMarkdown(string? html) => Render(Blocks(html ?? ""), MaxLength);

    /// <summary>What <see cref="ToMarkdown"/> made before headings without text were dropped.</summary>
    public static string? Former(string? html) => Render(Blocks(html ?? ""), MaxLength, keepEmptyHeadings: true);

    /// <summary>Everything a source says as clean text, cut at the end of a paragraph, as material for the writer.</summary>
    public static string Plain(SourceText source)
    {
        var summary = Blocks(source.Summary ?? "").ToList();
        var rest = Useful(Blocks(source.Full ?? source.Text ?? "")).Where(b => summary.All(s => s.Text != b.Text));
        var result = new StringBuilder();
        foreach (var (prefix, text) in summary.Concat(rest))
        {
            var line = (prefix == Item ? Item : "") + text;
            if (result.Length + line.Length + 1 > MaxPlainLength)
            {
                if (result.Length == 0)
                    result.Append(Shorten(line, MaxPlainLength));
                break;
            }
            result.Append(result.Length == 0 ? "" : "\n").Append(line);
        }
        return result.ToString();
    }

    /// <summary>What is shown while nobody writes a better text: the first source that has one in the language.</summary>
    public static string? Fallback(IEnumerable<SourceText> texts, string language) =>
        texts.Where(t => t.Language == language).Select(Fallback).FirstOrDefault(t => t is not null);

    private static string? Fallback(SourceText source)
    {
        var summary = Blocks(source.Summary ?? "").ToList();
        var rest = Useful(Blocks(source.Text ?? "")).Where(b => summary.All(s => s.Text != b.Text));
        return Render(summary.Concat(rest), MaxFallbackLength);
    }

    /// <summary>The texts of a store. A German one that is really English counts as missing.</summary>
    public static List<SourceText> Texts(string source, (string? Summary, string? Text) german, (string? Summary, string? Text) english)
    {
        var texts = new List<SourceText>();
        Add("de", German(german.Summary), German(german.Text));
        Add("en", english.Summary, english.Text);
        return texts;

        static string? German(string? html) => IsEnglish(html) ? null : html;

        void Add(string language, string? summary, string? text)
        {
            var result = new SourceText(source, language, summary, text);
            if (Fallback(result) is not null)
                texts.Add(result);
        }
    }

    // Stores answer in English when they have no German text.
    private static bool IsEnglish(string? html)
    {
        var (english, german) = CommonWords(AnyTag().Replace(html ?? "", " "));
        return english >= 2 && english > german;
    }

    /// <summary>How many words of a text are typical for each language.</summary>
    internal static (int English, int German) CommonWords(string text)
    {
        var words = Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).ToList();
        return (words.Count(EnglishWords.Contains), words.Count(GermanWords.Contains));
    }

    /// <summary>The number in "steam:400" and the like, or null.</summary>
    public static long? IdIn(string? sources, string name) =>
        sources?.Split(' ').Select(s => s.Split(':'))
            .Select(s => s.Length == 2 && s[0] == name && long.TryParse(s[1], out var id) && id > 0 ? id : (long?)null)
            .FirstOrDefault(id => id is not null);

    public static int? YearIn(string? date) =>
        Year().Match(date ?? "") is { Success: true } match ? int.Parse(match.Value) : null;

    private static string? Render(
        IEnumerable<(string Prefix, string Text)> blocks, int maxLength, bool keepEmptyHeadings = false)
    {
        var all = blocks.ToList();
        var result = new StringBuilder();
        var last = "";
        // Where the last block ends that is no heading, so that none is left with nothing below it.
        var end = 0;
        for (var i = 0; i < all.Count; i++)
        {
            var (prefix, text) = all[i];
            if (!keepEmptyHeadings && prefix == Heading && (i + 1 == all.Count || all[i + 1].Prefix == Heading))
                continue;
            var gap = result.Length == 0 ? "" : prefix == Item && last == Item ? "\n" : "\n\n";
            var room = maxLength - result.Length - gap.Length - prefix.Length;
            if (text.Length > room && result.Length > maxLength / 3)
                break;
            result.Append(gap).Append(prefix).Append(Escape(Shorten(text, Math.Max(room, 1))));
            last = prefix;
            if (prefix != Heading || keepEmptyHeadings)
                end = result.Length;
            if (text.Length > room)
                break;
        }
        return end == 0 ? null : result.ToString(0, end);
    }

    // Warnings in front of the text and advertising say nothing about the game.
    private static IEnumerable<(string Prefix, string Text)> Useful(IEnumerable<(string Prefix, string Text)> blocks)
    {
        var leading = true;
        foreach (var block in blocks)
        {
            if (Advertising().IsMatch(block.Text) || leading && Notice().IsMatch(block.Text))
                continue;
            leading &= block.Prefix == Heading;
            yield return block;
        }
    }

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

    // The source meant these characters as they are, not as Markdown.
    internal static string Escape(string text) => LineStart().Replace(Special().Replace(text, @"\$0"), @"$1\$2");

    private static readonly HashSet<string> EnglishWords =
        ["the", "and", "of", "to", "is", "with", "you", "your", "for", "that", "as", "are", "from", "this", "an", "on"];

    private static readonly HashSet<string> GermanWords =
        ["der", "die", "das", "und", "ist", "ein", "eine", "einem", "einen", "mit", "den", "dem", "des", "von", "zu", "zum", "sich",
            "auf", "für", "nicht", "im", "auch", "als", "oder", "du", "wir", "sie", "deine", "dein"];

    [GeneratedRegex(@"\p{L}+")]
    private static partial Regex Word();

    [GeneratedRegex(@"^(achtung|attention)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Notice();

    [GeneratedRegex(@"wishlist|wunschliste|season pass|newsletter|discord", RegexOptions.IgnoreCase)]
    private static partial Regex Advertising();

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
