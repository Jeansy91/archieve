using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>Picks the right game from the results of an online search.</summary>
public static partial class TitleMatch
{
    /// <summary>The title without additions in brackets, such as "(GOG)".</summary>
    public static string SearchTerm(string title) => Brackets().Replace(title, " ").Trim();

    /// <summary>Whether both name the same game, word for word.</summary>
    public static bool IsSame(string title, string name) => Words(SearchTerm(title)) is var words && words == Words(SearchTerm(name));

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
}
