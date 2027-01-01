using System.Text.Json.Serialization;

namespace Archieve.Server.Library;

/// <summary>The introductions of the German and English Wikipedia articles, found through Wikidata.</summary>
public class Wikipedia(HttpClient http)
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
    /// <exception cref="HttpRequestException">Wikipedia is unreachable or refuses the request.</exception>
    public async Task<List<SourceText>> FindAsync(string title, IReadOnlyList<string> claims, bool searchByTitle, CancellationToken ct)
    {
        Entity? game = null;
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
            game = TitleMatch.Best(title, names.Select(n => Tuple.Create(n.Entity, n.Name)).ToList(), n => n.Item2)?.Item1;
        }

        var texts = new List<SourceText>();
        foreach (var language in Languages)
        {
            if (game?.Sitelinks?.GetValueOrDefault(language + "wiki") is not { } link)
                continue;
            var answer = await http.GetFromJsonAsync<PageAnswer>(
                $"https://{language}.wikipedia.org/w/api.php?action=query&prop=extracts&explaintext=1&exintro=1&redirects=1"
                + $"&format=json&formatversion=2&titles={Uri.EscapeDataString(link.Title)}", ct);
            if (answer?.Query?.Pages?.FirstOrDefault()?.Extract is { } extract && !string.IsNullOrWhiteSpace(extract))
                texts.Add(new SourceText($"wikipedia:{language}:{link.Title.Replace(' ', '_')}", language, null, Paragraphs(extract)));
        }
        return texts;
    }

    // Plain text as HTML, like the texts of the shops.
    private static string Paragraphs(string text) =>
        string.Concat(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => $"<p>{line.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")}</p>"));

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
