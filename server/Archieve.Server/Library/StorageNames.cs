using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <param name="Suggestion">What the version should be called instead, without extension.</param>
/// <param name="IsUnclear">It does not fit the scheme and nothing can be proposed.</param>
public record LabelCheck(string? Suggestion, bool IsUnclear)
{
    public static readonly LabelCheck Fits = new(null, false);
}

/// <summary>How folders of games and their versions should be called.</summary>
public static partial class StorageNames
{
    private const int MaxPattern = 100;
    private const int MaxName = 200;
    private const char Gone = '\0';
    private const string Forbidden = "/\\:*?\"<>|";
    private const string OpeningBrackets = "[({";
    private const string ClosingBrackets = "])}";
    private static readonly string[] Placeholders = ["{Titel}", "{Edition}", "{Jahr}"];

    // Server and container run without ICU, where string.Normalize does nothing. This composes the Latin
    // letters that a Mac stores decomposed.
    private static readonly Dictionary<(char, char), char> Composed = new (char Mark, string Bases, string Letters)[]
    {
        ('\u0300', "AEIOUaeiou", "ÀÈÌÒÙàèìòù"),
        ('\u0301', "AEIOUYaeiouyCcNnSsZz", "ÁÉÍÓÚÝáéíóúýĆćŃńŚśŹź"),
        ('\u0302', "AEIOUaeiou", "ÂÊÎÔÛâêîôû"),
        ('\u0303', "ANOano", "ÃÑÕãñõ"),
        ('\u0307', "Zz", "Żż"),
        ('\u0308', "AEIOUaeiouy", "ÄËÏÖÜäëïöüÿ"),
        ('\u030A', "AaUu", "ÅåŮů"),
        ('\u030C', "CcDEeNnRrSsTZz", "ČčĎĚěŇňŘřŠšŤŽž"),
        ('\u0327', "Cc", "Çç"),
        ('\u0328', "AaEe", "ĄąĘę"),
    }.SelectMany(m => m.Bases.Select((letter, i) => (Key: (letter, m.Mark), Value: m.Letters[i])))
        .ToDictionary(m => m.Key, m => m.Value);

    public static string? PatternProblem(string pattern)
    {
        if (pattern.Length > MaxPattern)
            return $"Das Muster für Ordnernamen darf höchstens {MaxPattern} Zeichen lang sein.";
        int Count(string placeholder) => (pattern.Length - pattern.Replace(placeholder, "").Length) / placeholder.Length;
        if (Count("{Titel}") != 1)
            return "Das Muster für Ordnernamen muss {Titel} genau einmal enthalten.";
        var rest = Placeholders.Aggregate(pattern, (text, placeholder) => text.Replace(placeholder, ""));
        if (Count("{Edition}") > 1 || Count("{Jahr}") > 1 || rest.Contains('{') || rest.Contains('}'))
            return "Nutze {Edition} und {Jahr} höchstens einmal und keine anderen geschweiften Klammern.";
        if (pattern.Any(c => char.IsControl(c) || Forbidden.Contains(c)))
            return "Lass im Muster für Ordnernamen die Zeichen / \\ : * ? \" < > | weg.";
        if (pattern[0] is '.' or '_' || pattern[^1] is '.' or ' ')
            return "Das Muster darf nicht mit Punkt oder Unterstrich beginnen und nicht mit Punkt oder Leerzeichen enden.";
        return null;
    }

    /// <summary>
    /// The folder name that the pattern gives for a game, usable on Windows. A missing edition or year takes the
    /// brackets and separators around it along. Null if no usable name comes out.
    /// </summary>
    public static string? FolderName(string pattern, string title, string? edition, int? year)
    {
        var name = CleanValue(title);
        if (name == "")
            return null;
        var cleanedEdition = CleanValue(edition ?? "");

        var template = pattern;
        if (cleanedEdition == "")
            template = template.Replace("{Edition}", Gone.ToString());
        if (year is null)
            template = template.Replace("{Jahr}", Gone.ToString());
        string before;
        do
        {
            before = template;
            template = EmptyBrackets().Replace(template, Gone.ToString());
        }
        while (template != before);
        while (template.Contains(Gone))
            template = RemoveFirstGap(template);

        // Placeholders first, so that a title with braces stays as it is.
        var result = PlaceholderPattern().Replace(template, m => m.Value switch
        {
            "{Titel}" => name,
            "{Edition}" => cleanedEdition,
            _ => year!.Value.ToString(),
        });
        // A leading "." or "_" would hide the game from the scan.
        result = Spaces().Replace(result, " ").TrimStart('.', '_', ' ').TrimEnd('.', ' ');
        return result.Length is 0 or > MaxName || IsDevice(result) ? null : result;
    }

    private static string RemoveFirstGap(string template) => Gap().Replace(template, m =>
    {
        var end = m.Index + m.Length;
        var isAtEdge = m.Index == 0 || OpeningBrackets.Contains(template[m.Index - 1])
            || end == template.Length || ClosingBrackets.Contains(template[end]);
        // What stood in front belonged to the missing value.
        return isAtEdge ? "" : m.Groups["after"].Length > 0 ? m.Groups["after"].Value : m.Groups["before"].Value;
    }, 1);

    private static string CleanValue(string value)
    {
        var replaced = value.Replace(": ", " - ").Replace(":", " - ")
            .Replace('/', '-').Replace('\\', '-').Replace('|', '-');
        var kept = string.Concat(replaced.Where(c => !char.IsControl(c) && !"?*\"<>™®".Contains(c)));
        return Spaces().Replace(kept, " ").Trim().TrimEnd('.', ' ');
    }

    /// <summary>Names that Windows takes for a device, whatever the ending.</summary>
    public static bool IsDevice(string name)
    {
        var stem = name.Split('.')[0].TrimEnd(' ');
        return Device().IsMatch(stem);
    }

    /// <summary>The form in which names are compared, together with ignoring case.</summary>
    public static string Compose(string name)
    {
        var result = new List<char>(name.Length);
        foreach (var c in name)
        {
            if (result.Count > 0 && Composed.TryGetValue((result[^1], c), out var composed))
                result[^1] = composed;
            else
                result.Add(c);
        }
        return new string([.. result]);
    }

    public static bool SameName(string a, string b) => Compose(a).Equals(Compose(b), StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks the name of a version against "v1.2", "v1.1-to-v1.2", each perhaps with "-linux" or "-mac".</summary>
    /// <param name="label">The name of the archive without extension, or of the folder.</param>
    /// <param name="titles">What the game is called, which does not belong in front of a version.</param>
    public static LabelCheck CheckLabel(string label, params string[] titles)
    {
        var rewritten = Rewrite(label);
        foreach (var title in titles.Select(Compose).OrderByDescending(t => t.Length))
        {
            if (WithoutTitle(Compose(label), title) is not { } rest || Rewrite(rest) is var shorter && !IsInScheme(shorter))
                continue;
            rewritten = shorter;
            break;
        }

        if (IsInScheme(rewritten))
            return rewritten.Equals(label, StringComparison.OrdinalIgnoreCase) ? LabelCheck.Fits : new LabelCheck(rewritten, false);
        // A rule that only damages a fitting name does not apply.
        return IsInScheme(label) ? LabelCheck.Fits : new LabelCheck(null, true);
    }

    private static string? WithoutTitle(string label, string title)
    {
        var words = NoLetters().Split(title).Where(w => w != "").Select(Regex.Escape).ToList();
        if (words.Count == 0)
            return null;
        var match = Regex.Match(
            label, $@"^[^\p{{L}}\p{{Nd}}]*{string.Join(@"[^\p{L}\p{Nd}]*", words)}[^\p{{L}}\p{{Nd}}]+",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success && match.Length < label.Length ? label[match.Length..] : null;
    }

    private static string Rewrite(string label)
    {
        var body = label.Trim();
        var suffix = "";
        if (SystemAtEnd().Match(body) is { Success: true } system)
        {
            body = body[..system.Index];
            var word = system.Groups["word"].Value.ToLowerInvariant();
            suffix = word == "linux" ? "-linux" : word.StartsWith("win", StringComparison.Ordinal) ? "" : "-mac";
        }
        var parts = To().Split(body);
        if (parts.Length != 2 || !parts.All(p => p.Any(char.IsAsciiDigit)))
            parts = [body];
        return string.Join("-to-", parts.Select(WithPrefix)) + suffix;
    }

    private static string WithPrefix(string version) =>
        BareNumber().IsMatch(version) ? "v" + version
        : SpacedPrefix().Match(version) is { Success: true } match ? "v" + match.Groups["number"].Value
        : version;

    private static bool IsInScheme(string label)
    {
        var body = ProperSystem().Replace(label, "");
        var parts = ProperTo().Split(body);
        return parts.Length <= 2 && parts.All(p => Version().IsMatch(p) && !SystemAtEnd().IsMatch(p));
    }

    [GeneratedRegex(@"[\[({][\s\-–,;_+~.\x00]*\x00[\s\-–,;_+~.\x00]*[\])}]")]
    private static partial Regex EmptyBrackets();

    [GeneratedRegex(@"(?<before>[\s\-–,;_+~.]*)\x00(?<after>[\s\-–,;_+~.]*)")]
    private static partial Regex Gap();

    [GeneratedRegex(@"\{(Titel|Edition|Jahr)\}")]
    private static partial Regex PlaceholderPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(COM|LPT)[0-9¹²³])$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Device();

    [GeneratedRegex(@"[^\p{L}\p{Nd}]+")]
    private static partial Regex NoLetters();

    // A digit somewhere, but none at the start, and neither spaces nor "_".
    [GeneratedRegex(@"^(?=[^\s_]*[0-9])[^\s_0-9][^\s_]*$")]
    private static partial Regex Version();

    [GeneratedRegex(@"-(linux|mac)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProperSystem();

    [GeneratedRegex(@"(?:\s*\(\s*(?<word>linux|macos|mac|osx|windows|win64|win)\s*\)|[\s_-]+(?<word>linux|macos|mac|osx|windows|win64|win))$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SystemAtEnd();

    [GeneratedRegex(@"\s+-\s+to\s+-\s+|-to-|\s+to\s+|_to_", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex To();

    [GeneratedRegex(@"-to-", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProperTo();

    [GeneratedRegex(@"^[0-9]+(\.[0-9]+)*[a-z]?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareNumber();

    [GeneratedRegex(@"^(?:v|ver\.?|version)[\s_]+(?<number>[0-9]+(\.[0-9]+)*[a-z]?)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpacedPrefix();
}
