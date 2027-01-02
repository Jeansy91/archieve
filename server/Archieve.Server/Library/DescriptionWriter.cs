using System.Text;

namespace Archieve.Server.Library;

/// <summary>One language of a written description. All parts are plain text, no Markdown.</summary>
/// <param name="Intro">Starts with the title. Paragraphs are separated by empty lines.</param>
public record GameText(string Headline, string Intro, IReadOnlyList<GameSection> Sections, string Closing);

public record GameSection(string Heading, string Lead, IReadOnlyList<GamePoint> Points);

public record GamePoint(string Keyword, string Text);

/// <summary>The written description of a game in both languages.</summary>
/// <param name="By">Stored with the texts, for example the name of the model.</param>
public record GameTexts(GameText? German, GameText? English, string By);

/// <summary>Writes a description from what the sources say, so that all games are described alike.</summary>
public interface IDescriptionWriter
{
    bool IsConfigured { get; }

    /// <summary>Writes the description of one game.</summary>
    /// <param name="sources">Never empty.</param>
    /// <returns>Null if there is nothing to write from these sources.</returns>
    /// <exception cref="WriterException">The writer is unreachable, refuses the request or answers nonsense.</exception>
    Task<GameTexts?> WriteAsync(string title, string? edition, IReadOnlyList<SourceText> sources, CancellationToken ct);
}

public enum WriterFailure
{
    /// <summary>Too many requests, later again.</summary>
    RateLimited,

    /// <summary>Nothing works until the settings change: key, credit, model or address.</summary>
    Refused,

    /// <summary>The provider is unreachable or broken for now.</summary>
    Unavailable,

    /// <summary>The request was not accepted, which may be about this game only.</summary>
    Rejected,

    /// <summary>The answer is unusable. Only this game is affected.</summary>
    Content,
}

/// <summary>
/// The message is German and shown to admins. It never carries anything of the provider's answer,
/// which may repeat the key.
/// </summary>
public class WriterException(WriterFailure failure, string message, TimeSpan? retryAfter = null) : Exception(message)
{
    public WriterFailure Failure => failure;
    public TimeSpan? RetryAfter => retryAfter;
}

/// <summary>The one layout of all written descriptions.</summary>
public static class DescriptionMarkdown
{
    /// <summary>Turns a written description into Markdown.</summary>
    /// <returns>Null if the text is empty.</returns>
    public static string? Render(GameText text, string title)
    {
        var result = new StringBuilder();
        Add(Bold(Collapse(text.Headline)));
        Add(Intro(text.Intro, Collapse(title)));
        foreach (var section in (text.Sections ?? []).OfType<GameSection>())
        {
            var lead = Line(section.Lead);
            var points = string.Join('\n', (section.Points ?? []).Select(Point).Where(p => p != ""));
            if (lead == "" && points == "")
                continue;
            var heading = Line(section.Heading);
            if (heading != "")
                Add("## " + heading);
            Add(lead);
            Add(points);
        }
        Add(Bold(Collapse(text.Closing)));
        return result.Length == 0 ? null : result.ToString();

        void Add(string block)
        {
            if (block != "")
                result.Append(result.Length == 0 ? "" : "\n\n").Append(block);
        }
    }

    private static string Bold(string text) => text == "" ? "" : $"**{StoreText.Escape(text)}**";

    private static string Intro(string? text, string title)
    {
        var paragraphs = (text ?? "").ReplaceLineEndings("\n").Split("\n\n").Select(Collapse).Where(p => p != "").ToList();
        return string.Join("\n\n", paragraphs.Select((p, i) =>
            i == 0 && title != "" && p.StartsWith(title, StringComparison.OrdinalIgnoreCase)
                // Not in the middle of a word, such as "Portals" for "Portal".
                && (p.Length == title.Length || !char.IsLetterOrDigit(p[title.Length]))
                    ? Bold(p[..title.Length]) + StoreText.Escape(p[title.Length..])
                    : StoreText.Escape(p)));
    }

    private static string Point(GamePoint? point)
    {
        var keyword = Collapse(point?.Keyword).TrimEnd(':', ' ');
        var text = Line(point?.Text);
        if (keyword == "")
            return text == "" ? "" : "- " + text;
        return text == "" ? $"- {Bold(keyword)}" : $"- **{StoreText.Escape(keyword)}:** {text}";
    }

    private static string Collapse(string? text) =>
        string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string Line(string? text) => StoreText.Escape(Collapse(text));
}
