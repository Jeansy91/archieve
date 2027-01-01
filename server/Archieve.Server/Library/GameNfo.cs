using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>
/// "game.nfo": what is known about a game, as XML next to its files. People may edit it. A missing element
/// says nothing, an empty one says that there is nothing. Elements of other programs stay as they are.
/// </summary>
public class GameNfo
{
    private const long MaxBytes = 1_000_000;
    private const string Root = "game";

    private readonly XDocument _document;

    private GameNfo(XDocument document) => _document = document;

    public static GameNfo Empty() => new(new XDocument(new XElement(Root)));

    /// <summary>Returns null if the file is something else, for example the text file of another program.</summary>
    /// <exception cref="IOException">The file cannot be read.</exception>
    public static GameNfo? Read(FileInfo file)
    {
        if (file.Length > MaxBytes)
            return null;
        try
        {
            using var stream = file.OpenRead();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var document = XDocument.Load(reader);
            return document.Root?.Name == Root ? new GameNfo(document) : null;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>Lets links and installed games survive when the database has to be built again.</summary>
    public Guid? Id => Guid.TryParse(Value("id"), out var id) && id != Guid.Empty ? id : null;

    public DateTime? AddedAt =>
        DateTime.TryParse(Value("added"), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var date)
            ? date
            : null;

    public void ApplyTo(Game game, DateTime now)
    {
        if (Line("title", 200) is { Length: > 0 } title)
            game.Title = title;
        if (Line("edition", 60) is { } edition)
            game.Edition = NullIfEmpty(edition);
        if (Line("genre", 60) is { } genre)
            game.Genre = NullIfEmpty(genre);
        if (Line("developer", 200) is { } developer)
            game.Developer = NullIfEmpty(developer);
        if (Value("year") is { } year)
            game.Year = int.TryParse(year, out var number) && number is > 1900 and < 2200 ? number : null;
        if (Line("source", 200) is { } source)
        {
            game.DetailsSource = NullIfEmpty(source);
            if (source != "")
                game.DetailsCheckedAt ??= now;
        }
        if (Value("description") is { } description)
        {
            var found = Value("founddescription");
            var isOwn = found is not null ? found != description : game.DetailsSource is null;
            game.Description = NullIfEmpty(found ?? (isOwn ? "" : description));
            game.OwnDescription = isOwn ? NullIfEmpty(description) : null;
        }
        if (_document.Root!.Element("versions") is { } versions)
        {
            var order = versions.Elements("version").Select(v => v.Value.Trim()).Where(v => v != "").ToList();
            game.VersionOrder = order.Count > 0 ? order : null;
        }
        if (_document.Root!.Element("startfiles") is { } start)
        {
            game.StartFileWindows = StartFile(start, "windows", game.StartFileWindows);
            game.StartFileLinux = StartFile(start, "linux", game.StartFileLinux);
            game.StartFileMac = StartFile(start, "mac", game.StartFileMac);
        }
    }

    public byte[] With(Game game)
    {
        Set("id", game.Id.ToString());
        Set("title", game.Title);
        Set("edition", game.Edition);
        Set("year", game.Year?.ToString(CultureInfo.InvariantCulture));
        Set("genre", game.Genre);
        Set("developer", game.Developer);
        Set("description", game.OwnDescription ?? game.Description);
        // Only there to bring it back.
        if (game.OwnDescription is not null && game.Description is not null)
            Set("founddescription", game.Description);
        else
            _document.Root!.Element("founddescription")?.Remove();
        Set("versions", null).Add(game.VersionOrder?.Select(v => new XElement("version", Clean(v))));
        var start = Child(_document.Root!, "startfiles");
        Set(start, "windows", game.StartFileWindows);
        Set(start, "linux", game.StartFileLinux);
        Set(start, "mac", game.StartFileMac);
        Set("source", game.DetailsSource);
        Set("added", game.AddedAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        using var content = new MemoryStream();
        using (var writer = XmlWriter.Create(content, new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false), Indent = true, NewLineChars = "\n", NewLineHandling = NewLineHandling.None,
        }))
            _document.Save(writer);
        return content.ToArray();
    }

    private static XElement Child(XElement parent, string name)
    {
        var element = parent.Element(name);
        if (element is null)
            parent.Add(element = new XElement(name));
        return element;
    }

    private XElement Set(string name, string? value) => Set(_document.Root!, name, value);

    private static XElement Set(XElement parent, string name, string? value)
    {
        var element = Child(parent, name);
        element.RemoveNodes();
        if (!string.IsNullOrEmpty(value))
            element.Value = Clean(value);
        return element;
    }

    // XML cannot hold every character that a text may contain.
    private static string Clean(string text) =>
        string.Concat(text.EnumerateRunes().Where(r => r.Value > 0xFFFF || XmlConvert.IsXmlChar((char)r.Value)));

    private string? Value(string name) => _document.Root!.Element(name)?.Value.ReplaceLineEndings("\n").Trim();

    private string? Line(string name, int max)
    {
        var line = Value(name) is { } value ? string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) : null;
        return line?.Length > max ? line[..max] : line;
    }

    // A path that is not allowed says nothing, like a missing element.
    private static string? StartFile(XElement parent, string system, string? known) =>
        parent.Element(system) is { } element && GameFiles.TryStartFile(element.Value, out var path) ? path : known;

    private static string? NullIfEmpty(string value) => value == "" ? null : value;
}
