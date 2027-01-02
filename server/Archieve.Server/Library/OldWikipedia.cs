using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>
/// Earlier versions showed Wikipedia: entries such as "wikidata:Q1" and the texts of its articles. Games lose both,
/// from the database and from "game.nfo". Texts of admins and of the AI stay, also with the names of the articles
/// they are based on, as their licence asks for it.
/// </summary>
public static class OldWikipedia
{
    public static bool IsEntry(string? source) => source?.StartsWith("wikidata:", StringComparison.Ordinal) == true;

    public static bool IsIn(Game game) =>
        game.TextLinks().Concat(game.PictureEntries).Any(l => IsEntry(l.Source)) || HasArticle(game);

    // A text as it was found, not one that the AI wrote.
    private static bool HasArticle(Game game) =>
        game.DescriptionBy is null
        && game.DescriptionSources?.Split(' ').Any(s => s.StartsWith("wikipedia:", StringComparison.Ordinal)) == true;

    public static void Remove(Game game)
    {
        if (game.PictureEntries.Any(l => IsEntry(l.Source)))
            game.PictureEntries = [.. game.PictureEntries.Where(l => !IsEntry(l.Source))];
        if (game.TextLinks().Any(l => IsEntry(l.Source)))
            RemoveEntries(game);
        if (HasArticle(game))
        {
            // Loaded again from the other sources. Nothing else says which of the two texts came from where.
            (game.Description, game.DescriptionEn, game.DescriptionSources) = (null, null, null);
            game.TextsCheckedAt = null;
        }
    }

    private static void RemoveEntries(Game game)
    {
        var led = IsEntry(game.DetailsSource);
        var rest = game.TextLinks().Where(l => !IsEntry(l.Source)).ToList();
        var first = rest.FirstOrDefault();
        (game.DetailsSource, game.MatchName, game.MatchAddress) = (first?.Source, first?.Name, first?.Address);
        game.MoreTexts = [.. rest.Skip(1)];
        if (!led)
            return;
        // The next entry may know what Wikidata did not.
        game.DetailsCheckedAt = null;
        if (first is not null)
            return;
        // Nothing is left of the choice, so the game is looked up again. A year that only the entry brought goes.
        game.MatchState = null;
        if (game.Year == game.FoundYear && LibraryScanner.YearInName(game.Folder) is null)
            game.Year = null;
        game.FoundYear = null;
    }
}
