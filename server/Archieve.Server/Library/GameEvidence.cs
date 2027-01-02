using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>
/// Whether an entry is surely about a game: the AI must not get the text of a remake or of a game with a similar name.
/// </summary>
public static class GameEvidence
{
    public static bool IsSure(Game game, Candidate entry) => IsSure(game, entry.Names, entry.Years);

    public static bool IsSure(Game game, List<string> names, List<int> years) =>
        names.Any(n => TitleMatch.IsSame(TitleOf(game), n)) && Near(game.Year is { } year ? [year] : [], years);

    public static string TitleOf(Game game) => TitleMatch.Versioned(game.Title, game.Edition);

    /// <summary>Whether another shop's page is about the same game as the entry it belongs to.</summary>
    public static bool FitsTo(Candidate entry, Game game, IEnumerable<string> names, List<int> years)
    {
        var known = entry.Names.Append(TitleOf(game)).ToList();
        return names.Any(n => known.Any(k => TitleMatch.IsSame(k, n))) && Near(entry.Years, years);
    }

    // Without a known year on one side there is nothing that speaks against it.
    private static bool Near(List<int> wanted, List<int> found) =>
        wanted.Count == 0 || found.Count == 0 || wanted.Any(w => found.Any(f => Math.Abs(w - f) <= 1));
}
