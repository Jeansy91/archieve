using System.Net;
using System.Text.Json;

namespace Archieve.Server.Library;

/// <summary>A game as Wikidata knows it.</summary>
/// <param name="Names">Labels and other names, German and English.</param>
/// <param name="SteamIds">Its pages at Steam (P1733).</param>
/// <param name="GogSlugs">Its pages at GOG (P2725), without "game/".</param>
public record WikiGame(
    string Id, List<string> Names, List<int> Years, List<long> SteamIds, List<string> GogSlugs);

/// <summary>
/// What Wikidata knows about a game: names, years and shop pages, which help to find the game. Nothing of it is shown.
/// </summary>
public class Wikidata(HttpClient http, WikimediaLimit limit, TimeProvider time)
{
    private record SearchAnswer(SearchQuery? Query);
    private record SearchQuery(List<Hit>? Search);
    private record Hit(string Title);
    private record EntityAnswer(Dictionary<string, Entity>? Entities);
    private record Entity(
        Dictionary<string, Label>? Labels, Dictionary<string, List<Label>>? Aliases, Dictionary<string, JsonElement>? Claims);
    private record Label(string Value);

    /// <summary>Finds a game by a statement of its Wikidata entry, such as a shop ID.</summary>
    /// <returns>The game a shop page belongs to, or null. Of several ones the one with this title.</returns>
    /// <param name="claim">See <see cref="GameDetails.Claim"/>.</param>
    /// <exception cref="HttpRequestException">Wikidata is unreachable or refuses the request.</exception>
    public async Task<WikiGame?> FindByClaimAsync(string claim, string title, CancellationToken ct)
    {
        if (await SearchAsync($"haswbstatement:{claim}", ct) is not { Count: > 0 } ids)
            return null;
        var games = await EntitiesAsync(ids, ct);
        return games.FirstOrDefault(g => g.Names.Any(n => TitleMatch.IsSame(title, n))) ?? games.FirstOrDefault();
    }

    /// <summary>Searches Wikidata for games by title.</summary>
    /// <returns>Video games with a similar name, the best hit of the search first.</returns>
    /// <exception cref="HttpRequestException">Wikidata is unreachable or refuses the request.</exception>
    public async Task<List<WikiGame>> SearchByTitleAsync(string title, CancellationToken ct) =>
        // Q7889 is "video game".
        await SearchAsync($"{TitleMatch.Query(title)} haswbstatement:P31=Q7889", ct) is { Count: > 0 } ids
            ? await EntitiesAsync(ids, ct)
            : [];

    /// <summary>Loads the Wikidata entry with this ID.</summary>
    /// <exception cref="HttpRequestException">Wikidata is unreachable or refuses the request.</exception>
    public async Task<WikiGame?> ByIdAsync(string id, CancellationToken ct) => (await EntitiesAsync([id], ct)).FirstOrDefault();

    // All requests go through here.
    private async Task<T?> GetAsync<T>(string address, CancellationToken ct)
    {
        // Before the request, so that the wait does not count towards the timeout of the client.
        await limit.WaitAsync(ct);
        using var response = await http.GetAsync(address, ct);
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable
            && response.Headers.RetryAfter is { } retry && (retry.Delta ?? retry.Date - time.GetUtcNow()) is { } wait)
            throw new RetryLaterException(response.StatusCode, wait);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(ct);
    }

    private async Task<List<string>> SearchAsync(string search, CancellationToken ct)
    {
        var answer = await GetAsync<SearchAnswer>(
            "https://www.wikidata.org/w/api.php?action=query&list=search&format=json&srlimit=5"
            + $"&srsearch={Uri.EscapeDataString(search)}", ct);
        return answer?.Query?.Search?.Select(h => h.Title).ToList() ?? [];
    }

    private async Task<List<WikiGame>> EntitiesAsync(List<string> ids, CancellationToken ct)
    {
        var answer = await GetAsync<EntityAnswer>(
            "https://www.wikidata.org/w/api.php?action=wbgetentities&props=labels%7Caliases%7Cclaims"
            + $"&languages=de%7Cen&format=json&ids={Uri.EscapeDataString(string.Join('|', ids))}", ct);
        // In the order of the search, the best hit first.
        return [.. ids.Select(id => answer?.Entities?.GetValueOrDefault(id) is { } e ? Read(id, e) : null).OfType<WikiGame>()];
    }

    private static WikiGame Read(string id, Entity entity)
    {
        List<string> names =
        [
            .. entity.Labels?.Values.Select(l => l.Value) ?? [],
            .. entity.Aliases?.Values.SelectMany(a => a).Select(a => a.Value) ?? [],
        ];
        return new WikiGame(
            id, names, ReleaseYears(entity),
            [.. Strings(entity, "P1733").Select(v => long.TryParse(v, out var app) ? app : 0).Where(app => app > 0)],
            [.. Strings(entity, "P2725").Where(v => v.StartsWith("game/", StringComparison.Ordinal)).Select(v => v[5..])]);
    }

    private static IEnumerable<string> Strings(Entity entity, string property)
    {
        if (entity.Claims?.GetValueOrDefault(property) is not { ValueKind: JsonValueKind.Array } claims)
            yield break;
        foreach (var value in claims.EnumerateArray().Select(ValueOf).Where(v => v.ValueKind == JsonValueKind.String))
            yield return value.GetString()!;
    }

    // Undefined if the claim names no value.
    private static JsonElement ValueOf(JsonElement claim) =>
        claim.TryGetProperty("mainsnak", out var snak) && snak.TryGetProperty("datavalue", out var data)
            && data.TryGetProperty("value", out var value) ? value : default;

    // P577 is the date of publication, one per platform and region.
    private static List<int> ReleaseYears(Entity entity)
    {
        var years = new List<int>();
        if (entity.Claims?.GetValueOrDefault("P577") is not { ValueKind: JsonValueKind.Array } dates)
            return years;
        foreach (var value in dates.EnumerateArray().Select(ValueOf).Where(v => v.ValueKind != JsonValueKind.Undefined))
            // A date looks like "+2007-10-10T00:00:00Z".
            if (value.TryGetProperty("time", out var time)
                && time.GetString() is { Length: > 5 } written && int.TryParse(written.AsSpan(1, 4), out var year))
                years.Add(year);
        return years;
    }
}
