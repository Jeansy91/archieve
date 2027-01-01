using System.Globalization;
using System.Security.Cryptography;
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
    private const string HashName = "hash";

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
        (game.Description, game.OwnDescription) = Description(
            "description", "founddescription", game.Description, game.OwnDescription, isOwnIfUnknown: game.DetailsSource is null);
        // Only Archieve writes this element, always with a hash. Without one somebody added it by hand.
        (game.DescriptionEn, game.OwnDescriptionEn) = Description(
            "description_en", "founddescription_en", game.DescriptionEn, game.OwnDescriptionEn, isOwnIfUnknown: true);
        if (Line("descriptionby", 200) is { } by)
            game.DescriptionBy = NullIfEmpty(by);
        if (Line("descriptionsources", 2000) is { } sources)
        {
            game.DescriptionSources = NullIfEmpty(sources);
            game.TextsCheckedAt ??= now;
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
        SetDescription("description", "founddescription", game.Description, game.OwnDescription);
        SetDescription("description_en", "founddescription_en", game.DescriptionEn, game.OwnDescriptionEn);
        // Also known while a source is missing, so that the written texts are not taken for old ones.
        if (game.TextsCheckedAt is not null || game.DescriptionBy is not null)
            Set("descriptionby", game.DescriptionBy);
        // Its presence says that the texts need not be looked up again.
        if (game.TextsCheckedAt is not null)
            Set("descriptionsources", game.DescriptionSources);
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

    // A text somebody edited counts as an own one. The hash of the found text tells whether somebody did.
    private (string? Found, string? Own) Description(
        string name, string foundName, string? knownFound, string? knownOwn, bool isOwnIfUnknown)
    {
        if (Value(name) is not { } text)
            return (knownFound, knownOwn);
        if (Value(foundName) is { } found)
            return (NullIfEmpty(found), found != text ? NullIfEmpty(text) : null);

        var isOwn = _document.Root!.Element(name)!.Attribute(HashName)?.Value is { } hash ? hash != Hash(text)
            : knownOwn is not null && Normalize(knownOwn) == text ? true
            : knownFound is not null ? Normalize(knownFound) != text
            : isOwnIfUnknown;
        if (!isOwn)
            return (NullIfEmpty(text), null);
        return text == "" ? (null, null) : (knownFound, text);
    }

    private void SetDescription(string name, string foundName, string? found, string? own)
    {
        Set(name, own ?? found).SetAttributeValue(HashName, own is null ? Hash(found ?? "") : null);
        // Only there to bring it back. Empty, it says that the text above is an own one.
        if (own is null)
            _document.Root!.Element(foundName)?.Remove();
        else
            Set(foundName, found);
    }

    // As the text reads after it was written to the file and read again.
    private static string Normalize(string text) => Clean(text).ReplaceLineEndings("\n").Trim();

    private static string Hash(string text) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(text))))[..12];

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
