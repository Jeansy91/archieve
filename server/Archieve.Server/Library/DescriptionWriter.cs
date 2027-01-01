using System.Text;

namespace Archieve.Server.Library;

/// <summary>One language of a written description. Plain text, no Markdown.</summary>
/// <param name="Intro">Paragraphs are separated by empty lines.</param>
public record GameText(string Intro, string? Gameplay, IReadOnlyList<string> Features);

public record GameTexts(GameText? German, GameText? English);

/// <summary>Writes a description from what the sources say, so that all games are described alike.</summary>
public interface IDescriptionWriter
{
    bool IsConfigured { get; }

    /// <summary>Stored with the text, for example the name of the model.</summary>
    string Name { get; }

    /// <param name="sources">Never empty.</param>
    /// <returns>Null if there is nothing to write from these sources.</returns>
    /// <exception cref="HttpRequestException">The writer is unreachable or refuses the request.</exception>
    Task<GameTexts?> WriteAsync(string title, IReadOnlyList<SourceText> sources, CancellationToken ct);
}

/// <summary>The one layout of all written descriptions.</summary>
public static class DescriptionMarkdown
{
    /// <returns>Null if the text is empty.</returns>
    public static string? Render(GameText text, string language)
    {
        var german = language == "de";
        var result = new StringBuilder();
        Add(Paragraphs(text.Intro));
        Section(german ? "Spielprinzip" : "Gameplay", Paragraphs(text.Gameplay));
        Section(german ? "Merkmale" : "Features",
            string.Join('\n', (text.Features ?? []).Select(Line).Where(f => f != "").Select(f => "- " + f)));
        return result.Length == 0 ? null : result.ToString();

        void Section(string heading, string content)
        {
            if (content != "")
                Add($"### {heading}\n\n{content}");
        }

        void Add(string block)
        {
            if (block != "")
                result.Append(result.Length == 0 ? "" : "\n\n").Append(block);
        }
    }

    private static string Paragraphs(string? text) =>
        string.Join("\n\n", (text ?? "").ReplaceLineEndings("\n").Split("\n\n").Select(Line).Where(p => p != ""));

    private static string Line(string? text) =>
        StoreText.Escape(string.Join(' ', (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)));
}
