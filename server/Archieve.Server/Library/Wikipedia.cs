using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>
/// The German and English Wikipedia articles, found through Wikidata. Only their introductions are shown,
/// the writer gets what else says something about the game.
/// </summary>
public partial class Wikipedia(HttpClient http)
{
    private record SearchAnswer(SearchQuery? Query);
    private record SearchQuery(List<Hit>? Search);
    private record Hit(string Title);
    private record EntityAnswer(Dictionary<string, Entity>? Entities);
    private record Entity(Dictionary<string, Link>? Sitelinks, Dictionary<string, Label>? Labels);
    private record Link(string Title);
    private record Label(string Value);
    private record PageAnswer(PageQuery? Query);
    private record PageQuery(List<Page>? Pages);
    private record Page([property: JsonPropertyName("extract")] string? Extract);

    private static readonly string[] Languages = ["de", "en"];

    /// <param name="claims">See <see cref="GameDetails.Claim"/>.</param>
    /// <param name="searchByTitle">No shop knows the game, so its title is all there is.</param>
    /// <returns>The articles, and whether they are surely about this game.</returns>
    /// <exception cref="HttpRequestException">Wikipedia is unreachable or refuses the request.</exception>
    public async Task<(List<SourceText> Texts, bool IsSure)> FindAsync(string title, IReadOnlyList<string> claims, bool searchByTitle, CancellationToken ct)
    {
        Entity? game = null;
        var isSure = true;
        foreach (var claim in claims)
            if (game is null && await SearchAsync($"haswbstatement:{claim}", ct) is [var id, ..])
                game = (await EntitiesAsync([id], ct)).FirstOrDefault();
        if (game is null && searchByTitle
            // Q7889 is "video game".
            && await SearchAsync($"{TitleMatch.SearchTerm(title)} haswbstatement:P31=Q7889", ct) is { Count: > 0 } ids)
        {
            var names = (await EntitiesAsync(ids, ct))
                .SelectMany(e => (e.Labels?.Values.Select(l => l.Value) ?? [])
                    .Concat(e.Sitelinks?.Values.Select(l => l.Title) ?? [])
                    // Without "(Computerspiel)" and the like.
                    .Select(name => (Entity: e, Name: TitleMatch.SearchTerm(name))))
                .ToList();
            var best = TitleMatch.Best(title, names.Select(n => Tuple.Create(n.Entity, n.Name)).ToList(), n => n.Item2);
            game = best?.Item1;
            isSure = best is not null && TitleMatch.IsSame(title, best.Item2);
        }

        var texts = new List<SourceText>();
        foreach (var language in Languages)
        {
            if (game?.Sitelinks?.GetValueOrDefault(language + "wiki") is not { } link)
                continue;
            var answer = await http.GetFromJsonAsync<PageAnswer>(
                $"https://{language}.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&redirects=1"
                + $"&format=json&formatversion=2&titles={Uri.EscapeDataString(link.Title)}", ct);
            if (answer?.Query?.Pages?.FirstOrDefault()?.Extract is { } extract && !string.IsNullOrWhiteSpace(extract))
            {
                var (intro, full) = Article(extract);
                texts.Add(new SourceText($"wikipedia:{language}:{link.Title.Replace(' ', '_')}", language, null, intro, full));
            }
        }
        return (texts, isSure);
    }

    // Plain text with "== Heading ==" lines as HTML, like the texts of the shops. Sections about the reception,
    // the making of the game, its successors and sources are left out, with everything below them.
    private static (string Intro, string Full) Article(string text)
    {
        StringBuilder intro = new(), full = new();
        var isIntro = true;
        int? skipped = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Heading().Match(line) is { Success: true } heading)
            {
                isIntro = false;
                var level = heading.Groups[1].Length;
                if (level > skipped)
                    continue;
                var name = heading.Groups[2].Value;
                skipped = Dropped().IsMatch(name) ? level : null;
                if (skipped is null)
                    full.Append($"<h2>{Escape(name)}</h2>");
            }
            else if (skipped is null)
            {
                var paragraph = $"<p>{Escape(line)}</p>";
                full.Append(paragraph);
                if (isIntro)
                    intro.Append(paragraph);
            }
        }
        return (intro.ToString(), full.ToString());

        static string Escape(string line) => line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
    }

    [GeneratedRegex(@"^(={2,})\s*(.*?)\s*\1$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\b(Rezeption|Reception|Auszeichnung|Accolades|Awards|Weblinks|Einzelnachweise|References|Nachfolger|Sequel|See also|Siehe auch|Entwicklung|Development)",
        RegexOptions.IgnoreCase)]
    private static partial Regex Dropped();

    private async Task<List<string>> SearchAsync(string search, CancellationToken ct)
    {
        var answer = await http.GetFromJsonAsync<SearchAnswer>(
            "https://www.wikidata.org/w/api.php?action=query&list=search&format=json&srlimit=5"
            + $"&srsearch={Uri.EscapeDataString(search)}", ct);
        return answer?.Query?.Search?.Select(h => h.Title).ToList() ?? [];
    }

    private async Task<List<Entity>> EntitiesAsync(List<string> ids, CancellationToken ct)
    {
        var answer = await http.GetFromJsonAsync<EntityAnswer>(
            "https://www.wikidata.org/w/api.php?action=wbgetentities&props=sitelinks%7Clabels&sitefilter=dewiki%7Cenwiki"
            + $"&languages=de%7Cen&format=json&ids={Uri.EscapeDataString(string.Join('|', ids))}", ct);
        // In the order of the search, the best hit first.
        return [.. ids.Select(id => answer?.Entities?.GetValueOrDefault(id)).OfType<Entity>()];
    }
}
