using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>What a shop found, and the Wikidata entry of that shop page.</summary>
public class ShopHit(GameDetails details)
{
    public GameDetails Details => details;
    public WikiGame? Entity { get; set; }

    public IEnumerable<string> Names => (details.Names ?? []).Concat(Entity?.Names ?? []);

    // Shops often give the year of a re-release, so Wikidata's years count as well.
    public List<int> Years => [.. details.Year is { } year ? [year] : Array.Empty<int>(), .. Entity?.Years ?? []];
}

/// <summary>
/// Whether a text is surely about a game: the AI must not get the text of a remake or of a game with a similar name.
/// </summary>
public static class GameEvidence
{
    public static bool IsSure(Game game, ShopHit hit) => Fits(game, hit.Names, hit.Years);

    /// <summary>The same for an entry that was found by the title only.</summary>
    public static bool IsSure(Game game, WikiGame entry) =>
        Fits(game, entry.Names.Concat(entry.Articles.Values), entry.Years);

    private static bool Fits(Game game, IEnumerable<string> names, List<int> years) =>
        names.Any(n => TitleMatch.IsSame(TitleOf(game), n)) && Near(game.Year is { } year ? [year] : [], years);

    public static string TitleOf(Game game) => TitleMatch.Versioned(game.Title, game.Edition);

    /// <summary>
    /// The shop hits that are surely about the game. With `trusted`, an admin has said that the first one is, and the
    /// others have to fit to it.
    /// </summary>
    public static List<ShopHit> Sure(Game game, List<ShopHit> hits, bool trusted) =>
        !trusted || hits.Count == 0
            ? [.. hits.Where(h => IsSure(game, h))]
            : [hits[0], .. hits.Skip(1).Where(h => FitsTo(hits[0], game, h.Entity?.Id, h.Names, h.Years))];

    /// <summary>Whether an entry or hit belongs to the same game as the hit that an admin trusts.</summary>
    public static bool FitsTo(ShopHit trusted, Game game, string? entry, IEnumerable<string> names, List<int> years)
    {
        var known = trusted.Names.Append(TitleOf(game)).ToList();
        return entry is not null && entry == trusted.Entity?.Id
            || names.Any(n => known.Any(k => TitleMatch.IsSame(k, n))) && Near(trusted.Years, years);
    }

    // Without a known year on one side there is nothing that speaks against it.
    private static bool Near(List<int> wanted, List<int> found) =>
        wanted.Count == 0 || found.Count == 0 || wanted.Any(w => found.Any(f => Math.Abs(w - f) <= 1));
}
