using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>Picks the right game from the results of an online search.</summary>
public static partial class TitleMatch
{
    /// <summary>The title without additions in brackets, such as "(GOG)".</summary>
    public static string SearchTerm(string title) => Brackets().Replace(title, " ").Trim();

    /// <summary>What the websites are asked for. Steam finds nothing if a dash stands alone, as in "Name - Subtitle".</summary>
    public static string Query(string title) => LoneDash().Replace(SearchTerm(title), "").Trim();

    /// <summary>The words of a title that tell which game it is, without those many titles share.</summary>
    public static HashSet<string> KeyWords(string title) =>
        [.. Words(SearchTerm(title)).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => !CommonWords.Contains(w) && !Number().IsMatch(w))];

    /// <summary>Whether a name has one of these words, which may also be just the beginning of a longer one: people search for "Witch".</summary>
    public static bool HasAny(HashSet<string> words, string name) =>
        KeyWords(name).Any(w => words.Contains(w) || words.Any(k => k.Length > 3 && w.StartsWith(k, StringComparison.Ordinal)));

    /// <summary>How far a name is from a title: 0 the same game, 1 one contains the other with the same numbers, 2 else.</summary>
    public static int Distance(string title, string name)
    {
        if (IsSame(title, name))
            return 0;
        var (wanted, found) = (Words(SearchTerm(title)), Words(name));
        return wanted != "" && found != "" && (wanted.Contains(found) || found.Contains(wanted)) && Numbers(wanted) == Numbers(found)
            ? 1
            : 2;
    }

    /// <summary>
    /// Whether both name the same game word for word, apart from editions at the end. Stricter than <see cref="Best"/>,
    /// for where another game does more harm than none. "Remastered" and the like are other games.
    /// </summary>
    public static bool IsSame(string title, string name) =>
        WithoutEdition(title) is var words && words != "" && words == WithoutEdition(name);

    /// <summary>The title without edition words at the end, for searching.</summary>
    public static string WithoutEditionWords(string title) => EditionSuffix().Replace(title, "").Trim(' ', '-', ':');

    /// <summary>Roman numbers as digits and the other way round, for searching.</summary>
    public static string OtherNumbers(string title) => string.Join(' ', title.Split(' ').Select(word =>
        Array.IndexOf(Roman, word.ToLowerInvariant()) is var roman and >= 0 ? $"{roman + 2}"
        : int.TryParse(word, out var number) && number >= 2 && number - 2 < Roman.Length ? Roman[number - 2].ToUpperInvariant()
        : word));

    /// <summary>The title of the version that is meant: "Remastered" may stand in the edition, "Gold Edition" says nothing.</summary>
    public static string Versioned(string title, string? edition) =>
        edition is not null && Version().IsMatch(edition) ? $"{title} {edition}" : title;

    private static string WithoutEdition(string title)
    {
        // Brackets such as "(Video Game)" say nothing, unless they name another version.
        var words = Words(Brackets().Replace(title, m => Version().IsMatch(m.Value) ? m.Value : " "));
        words = EditionOfVersion().Replace(words, "$1 ");
        while (EditionAtEnd().Match(words) is { Success: true } match)
            words = match.Groups[1].Value + " ";
        return words;
    }

    /// <summary>
    /// Searches also return games that are only loosely similar. No cover is better than a wrong one,
    /// so one title has to contain the other. Their numbers must agree: "Doom" is not "Doom 3".
    /// </summary>
    public static T? Best<T>(string title, IReadOnlyCollection<T> results, Func<T, string> nameOf) where T : class
    {
        var wanted = Words(SearchTerm(title));
        if (wanted.Length == 0)
            return null;
        var named = results.Select(r => (Result: r, Name: Words(nameOf(r)))).Where(r => r.Name.Length > 0).ToList();
        return named.FirstOrDefault(r => r.Name == wanted).Result
            ?? named.Where(r => r.Name.Contains(wanted) && Numbers(r.Name) == Numbers(wanted))
                .OrderBy(r => r.Name.Length).FirstOrDefault().Result
            ?? named.Where(r => wanted.Contains(r.Name) && Numbers(r.Name) == Numbers(wanted))
                .OrderByDescending(r => r.Name.Length).FirstOrDefault().Result;
    }

    // A lone "I" is more often a word than a number.
    private static readonly string[] Roman =
        ["ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x", "xi", "xii", "xiii", "xiv", "xv", "xvi", "xvii", "xviii", "xix", "xx"];

    // Words of editions, and English and German words that say little. As Words() writes them.
    private static readonly HashSet<string> CommonWords =
    [
        .. "gold complete definitive deluxe ultimate enhanced special game of year goty standard legendary premium".Split(' '),
        .. "anniversary collectors remastered remaster remake hd redux reloaded edition bundle pack collection".Split(' '),
        .. "the a an and or in on to for at by with from".Split(' '),
        .. "der die das den dem des ein eine einen einem einer eines und oder von vom im am zu zum zur mit fur auf bei aus".Split(' '),
    ];

    private static string Numbers(string words) =>
        string.Join(' ', words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => w.All(char.IsDigit)));

    /// <summary>" the witcher 3 ": plain words between spaces, so that only whole words match.</summary>
    private static string Words(string text)
    {
        var plain = new StringBuilder(" ");
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (char.IsLetterOrDigit(c))
                plain.Append(char.ToLowerInvariant(c));
            else if (c is not ('\'' or '’' or '™' or '®') && plain[^1] != ' '
                && CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                plain.Append(' ');
        }
        if (plain[^1] != ' ')
            plain.Append(' ');
        var words = plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => Array.IndexOf(Roman, w) is var i and >= 0 ? $"{i + 2}" : w).ToList();
        return words.Count == 0 ? "" : $" {string.Join(' ', words)} ";
    }

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Brackets();

    // A dash within a word stays, as in "Half-Life".
    [GeneratedRegex(@"\s*(?<!\S)[-–—]+(?!\S)")]
    private static partial Regex LoneDash();

    [GeneratedRegex("^[0-9]+(st|nd|rd|th)?$")]
    private static partial Regex Number();

    [GeneratedRegex(@"\b(remaster(ed)?|remake|hd|redux|reloaded)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Version();

    // "Remastered Edition" is "Remastered".
    [GeneratedRegex("( (?:remastered|remake|hd|redux|reloaded)) edition $")]
    private static partial Regex EditionOfVersion();

    [GeneratedRegex(@"([\s:-]+((gold|complete|definitive|deluxe|ultimate|enhanced|special|game of the year|goty|standard|legendary|premium|anniversary|collector's)\s+edition|goty|complete|gold))+$",
        RegexOptions.IgnoreCase)]
    private static partial Regex EditionSuffix();

    // Something has to be left in front.
    [GeneratedRegex("^( .*?[^ ]) (?:(?:(?:[0-9]+(?:th)? )?anniversary|gold|complete|definitive|deluxe|ultimate|enhanced|special|collectors"
        + "|game of the year|goty|standard|legendary|premium) edition|goty|complete|gold) $")]
    private static partial Regex EditionAtEnd();
}
