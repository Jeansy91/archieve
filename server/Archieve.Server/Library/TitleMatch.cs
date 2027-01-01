using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>Picks the right game from the results of an online search.</summary>
public static partial class TitleMatch
{
    /// <summary>The title without additions in brackets, such as "(GOG)".</summary>
    public static string SearchTerm(string title) => Brackets().Replace(title, " ").Trim();

    /// <summary>
    /// Searches also return games that are only loosely similar. No cover is better than a wrong one,
    /// so one title has to contain the other.
    /// </summary>
    public static T? Best<T>(string title, IReadOnlyCollection<T> results, Func<T, string> nameOf) where T : class
    {
        var wanted = Words(SearchTerm(title));
        if (wanted.Length == 0)
            return null;
        var named = results.Select(r => (Result: r, Name: Words(nameOf(r)))).Where(r => r.Name.Length > 0).ToList();
        return named.FirstOrDefault(r => r.Name == wanted).Result
            ?? named.Where(r => r.Name.Contains(wanted)).OrderBy(r => r.Name.Length).FirstOrDefault().Result
            ?? named.Where(r => wanted.Contains(r.Name)).OrderByDescending(r => r.Name.Length).FirstOrDefault().Result;
    }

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
        return plain.Length == 1 ? "" : plain.ToString();
    }

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")]
    private static partial Regex Brackets();
}
