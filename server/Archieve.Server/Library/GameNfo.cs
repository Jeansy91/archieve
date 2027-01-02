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
    private const string FoundName = "found";
    private const string MatchName = "match";
    private const string WrittenName = "written";
    private const string PickedName = "picked";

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
        game.FoundGenre = FoundValue("genre") ?? game.FoundGenre;
        game.FoundDeveloper = FoundValue("developer") ?? game.FoundDeveloper;
        game.FoundYear = int.TryParse(FoundValue("year"), out var found) ? found : game.FoundYear;
        var picks = _document.Root!.Elements(PickedName)
            .Select(e => new PicturePick(e.Attribute("kind")?.Value ?? "", e.Value.Trim()))
            .Where(p => GameMedia.Kinds.Contains(p.Kind) && PictureOffers.IsId(p.Id)).DistinctBy(p => p.Id).ToList();
        if (picks.Count > 0)
            game.Picks = picks;
        var isOtherGame = Entries("source") is { } texts && ApplyEntry(game, texts, now);
        if (game.MatchState != "none" && Entries("picturesource") is { } shown)
            ApplyPictureEntries(game, shown);
        // Pictures chosen for the game that was there before go with it, if the pictures follow the texts.
        if (isOtherGame && game.PictureEntries.Count == 0)
            game.Picks = [];
        if (_document.Root!.Element("pictures") is { } pictures)
            game.WrittenPictures = [.. pictures.Elements("file")
                .Select(f => $"{f.Attribute("name")?.Value}|{f.Attribute("size")?.Value}|{f.Attribute(HashName)?.Value}")];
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
        if (_document.Root!.Element("hiddenversions") is { } hidden)
            game.HiddenVersions = HiddenVersions(hidden, game.HiddenVersions);
        if (_document.Root!.Element("renamedversions") is { } renamed)
            game.RenamedVersions = RenamedVersions(renamed, game.RenamedVersions);
        if (_document.Root!.Element("startfiles") is { } start)
        {
            game.StartEntries = [.. GamePackages.Systems.SelectMany(system =>
                StartEntries(start, system, game.StartEntries.Where(e => e.System == system)))];
        }
    }

    // The valid entries of the elements with this name, each once. Null if they say nothing.
    private List<string>? Entries(string name)
    {
        var values = _document.Root!.Elements(name).Select(e => e.Value.Trim()).ToList();
        values.RemoveAll(OldWikipedia.IsEntry);
        var valid = values.Where(GameMatcher.IsSource).Distinct().Take(Game.MaxEntries).ToList();
        return values.Count == 0 || valid.Count == 0 && values.Any(v => v != "") ? null : valid;
    }

    // Archieve notes what it wrote, so that a change by hand shows. Without the note, a database that already read
    // this file and knows other entries says so.
    private bool IsChanged(Game game, string name, List<string> entries, List<GameLink> known) =>
        _document.Root!.Elements(name).Attributes(WrittenName).FirstOrDefault()?.Value is { } written
            ? string.Join(' ', written.Split(' ').Where(s => !OldWikipedia.IsEntry(s))) != string.Join(' ', entries)
            : game.NfoVersion is not null && !entries.SequenceEqual(known.Select(l => l.Source).Where(s => !OldWikipedia.IsEntry(s)));

    private static List<GameLink> Links(Game game, IEnumerable<string> sources)
    {
        var known = game.TextLinks().Concat(game.PictureEntries).ToList();
        return [.. sources.Select(s => known.Find(l => l.Source == s) ?? new GameLink(s, null, GameMatcher.AddressOf(s)))];
    }

    // True if the leading entry was changed by hand.
    private bool ApplyEntry(Game game, List<string> sources, DateTime now)
    {
        var match = _document.Root!.Elements("source").Attributes(MatchName).FirstOrDefault()?.Value;
        var known = game.TextLinks().Where(l => !OldWikipedia.IsEntry(l.Source)).ToList();
        var changed = IsChanged(game, "source", sources, known);
        if (!changed && game.NfoVersion is not null && sources.SequenceEqual(known.Select(l => l.Source)))
        {
            if (sources.Count > 0)
                game.DetailsCheckedAt ??= now;
            return false;
        }
        var led = _document.Root!.Elements("source").Attributes(WrittenName).FirstOrDefault()?.Value.Split(' ')
                .FirstOrDefault(s => !OldWikipedia.IsEntry(s))
            ?? known.FirstOrDefault()?.Source;
        if (changed)
        {
            game.MatchState = sources.Count == 0 ? "none" : "manual";
            game.ReloadRequested = true;
            if (sources.Count == 0)
                game.PictureEntries = [];
        }
        else
            game.MatchState = match is "sure" or "unsure" or "manual" or "none" ? match : null;

        var links = Links(game, sources);
        var first = links.FirstOrDefault();
        (game.DetailsSource, game.MatchName, game.MatchAddress) = (first?.Source, first?.Name, first?.Address);
        game.MoreTexts = [.. links.Skip(1)];
        if (first is not null)
            game.DetailsCheckedAt ??= now;
        return changed && first?.Source != led;
    }

    private void ApplyPictureEntries(Game game, List<string> sources)
    {
        if (IsChanged(game, "picturesource", sources, game.PictureEntries))
            game.PicturesReloadRequested = true;
        // The same as the texts means that the pictures follow them.
        game.PictureEntries = sources.SequenceEqual(game.TextLinks().Select(l => l.Source)) ? [] : Links(game, sources);
    }

    private string? FoundValue(string name) => _document.Root!.Element(name)?.Attribute(FoundName)?.Value;

    public byte[] With(Game game)
    {
        Set("id", game.Id.ToString());
        Set("title", game.Title);
        Set("edition", game.Edition);
        Set("year", game.Year?.ToString(CultureInfo.InvariantCulture))
            .SetAttributeValue(FoundName, game.FoundYear?.ToString(CultureInfo.InvariantCulture));
        Set("genre", game.Genre).SetAttributeValue(FoundName, game.FoundGenre is { } genre ? Clean(genre) : null);
        Set("developer", game.Developer).SetAttributeValue(FoundName, game.FoundDeveloper is { } developer ? Clean(developer) : null);
        SetDescription("description", "founddescription", game.Description, game.OwnDescription);
        SetDescription("description_en", "founddescription_en", game.DescriptionEn, game.OwnDescriptionEn);
        // Also known while a source is missing, so that the written texts are not taken for old ones.
        if (game.TextsCheckedAt is not null || game.DescriptionBy is not null)
            Set("descriptionby", game.DescriptionBy);
        // Its presence says that the texts need not be looked up again.
        if (game.TextsCheckedAt is not null)
            Set("descriptionsources", game.DescriptionSources);
        Set("versions", null).Add(game.VersionOrder?.Select(v => new XElement("version", Clean(v))));
        Set("hiddenversions", null).Add(game.HiddenVersions.Select(h => new XElement(
            "version", new XAttribute("system", h.System), h.Version is { } version ? Clean(version) : null)));
        // Only there once something was renamed.
        if (game.RenamedVersions.Count > 0 || _document.Root!.Element("renamedversions") is not null)
            Set("renamedversions", null).Add(game.RenamedVersions.Select(r => new XElement(
                "version", new XAttribute("system", r.System), new XAttribute("old", Clean(r.Old)), Clean(r.New))));
        var start = Child(_document.Root!, "startfiles");
        foreach (var system in GamePackages.Systems)
            SetStartEntries(start, system, game.StartEntries.Where(e => e.System == system));
        var texts = game.TextLinks().Select(l => l.Source).ToList();
        SetEntries("source", texts, game.MatchState);
        // Without entries for pictures, an element that is there stays and says so.
        if (game.PictureEntries.Count > 0 || _document.Root!.Element("picturesource") is not null)
            SetEntries("picturesource", [.. game.PictureEntries.Select(l => l.Source)]);
        if (game.WrittenPictures is { Count: > 0 } written)
            Set("pictures", null).Add(written.Select(w => w.Split('|')).Where(w => w.Length == 3).Select(w =>
                new XElement("file", new XAttribute("name", Clean(w[0])), new XAttribute("size", w[1]), new XAttribute(HashName, w[2]))));
        else
            _document.Root!.Element("pictures")?.Remove();
        SetPicks(game.Picks);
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
        if (parent.Element(name) is { } known)
            return known;
        var element = new XElement(name);
        // In a file that was read, a new element gets a line of its own like the one before it.
        if (parent.Elements().LastOrDefault() is { } last)
            last.AddAfterSelf(Gap(last) is { } gap ? [new XText(gap), element] : new XNode[] { element });
        else
            parent.Add(element);
        return element;
    }

    private XElement Set(string name, string? value) => Set(_document.Root!, name, value);

    // One element per entry. The first one notes all of them.
    private void SetEntries(string name, List<string> sources, string? match = null)
    {
        var first = Set(name, sources.FirstOrDefault());
        first.SetAttributeValue(MatchName, match);
        first.SetAttributeValue(WrittenName, string.Join(' ', sources));
        ReplaceElements(_document.Root!, [first, .. sources.Skip(1).Select(s => new XElement(name, s))]);
    }

    // Only there if something was chosen.
    private void SetPicks(List<PicturePick> picks)
    {
        if (picks.Count == 0)
        {
            foreach (var old in _document.Root!.Elements(PickedName).ToList())
            {
                Gap(old)?.Remove();
                old.Remove();
            }
            return;
        }
        Child(_document.Root!, PickedName);
        ReplaceElements(_document.Root!,
            [.. picks.Select(p => new XElement(PickedName, new XAttribute("kind", p.Kind), p.Id))]);
    }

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

    // Entries that name no system are left out. If only such ones remain, the element says nothing.
    private static List<HiddenVersion> HiddenVersions(XElement parent, List<HiddenVersion> known)
    {
        var elements = parent.Elements("version").ToList();
        var valid = elements
            .Select(e => new HiddenVersion(
                e.Attribute("system")?.Value.Trim().ToLowerInvariant() ?? "", NullIfEmpty(e.Value.Trim())))
            .Where(h => GamePackages.Systems.Contains(h.System)).Distinct().ToList();
        return elements.Count > 0 && valid.Count == 0 ? known : valid;
    }

    // Read like the hidden versions.
    private static List<RenamedVersion> RenamedVersions(XElement parent, List<RenamedVersion> known)
    {
        var elements = parent.Elements("version").ToList();
        var valid = elements
            .Select(e => new RenamedVersion(
                e.Attribute("system")?.Value.Trim().ToLowerInvariant() ?? "", e.Attribute("old")?.Value.Trim() ?? "",
                e.Value.Trim()))
            .Where(r => GamePackages.Systems.Contains(r.System) && r.Old != "" && r.New != "").Distinct().ToList();
        return elements.Count > 0 && valid.Count == 0 ? known : valid;
    }

    // One element per entry. Entries that are not allowed are left out. If only such ones remain, the elements say
    // nothing, like missing ones. Empty elements say that there is nothing to start.
    private static IEnumerable<StartEntry> StartEntries(XElement parent, string system, IEnumerable<StartEntry> known)
    {
        var entries = new List<StartEntry>();
        var isAnyInvalid = false;
        var elements = parent.Elements(system).ToList();
        foreach (var element in elements)
        {
            var arguments = element.Attribute("arguments")?.Value.Trim() ?? "";
            if (!GameFiles.TryStartFile(element.Value, out var path))
                isAnyInvalid = true;
            else if (path is null)
                continue;
            else if (arguments.Length > StartEntry.MaxArguments || arguments.Any(char.IsControl))
                isAnyInvalid = true;
            else
                entries.Add(new StartEntry(system, path, EntryName(element.Attribute("name")?.Value), NullIfEmpty(arguments)));
        }
        return elements.Count == 0 || entries.Count == 0 && isAnyInvalid ? known : entries;
    }

    private static string? EntryName(string? value)
    {
        var line = string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        line = string.Concat(line.Where(c => !char.IsControl(c)));
        return NullIfEmpty(line.Length > StartEntry.MaxName ? line[..StartEntry.MaxName].TrimEnd() : line);
    }

    // Without entries one empty element stays.
    private static void SetStartEntries(XElement parent, string system, IEnumerable<StartEntry> entries) =>
        ReplaceElements(parent, entries.Select(entry => new XElement(
                system,
                entry.Name is { } name ? new XAttribute("name", Clean(name)) : null,
                entry.Arguments is { } arguments ? new XAttribute("arguments", Clean(arguments)) : null,
                Clean(entry.Path)))
            .DefaultIfEmpty(new XElement(system)).ToList());

    // Replaces the elements with the name of the new ones where they are.
    private static void ReplaceElements(XElement parent, List<XElement> elements)
    {
        var old = parent.Elements(elements[0].Name).ToList();
        if (old.Count == 0)
        {
            parent.Add(elements);
            return;
        }
        // People read the file, so every entry keeps its own line.
        var gap = Gap(old[0]);
        old.Skip(1).Select(Gap).OfType<XText>().ToList().ForEach(g => g.Remove());
        old[0].AddBeforeSelf(elements.SelectMany((e, i) => i > 0 && gap is not null ? [new XText(gap), e] : new XNode[] { e }));
        old.Remove();
    }

    // The line break and indent in front of an element.
    private static XText? Gap(XElement element) =>
        element.PreviousNode is XText text && string.IsNullOrWhiteSpace(text.Value) ? text : null;

    private static string? NullIfEmpty(string value) => value == "" ? null : value;
}
