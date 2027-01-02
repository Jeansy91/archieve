namespace Archieve.Server.Library;

/// <summary>One file among the extras of a game.</summary>
/// <param name="Path">Relative to the game's folder, with "/" between folders.</param>
/// <param name="Group">The folders below the kind, for example the name of an album. Empty if there are none.</param>
/// <param name="View">How it can be looked at: "image", "pdf", "audio" or "video". Null if only downloading makes sense.</param>
/// <param name="Version">Changes with the file, so a browser may keep it.</param>
public record ExtraFile(string Path, string Name, string Group, string? View, long Size, string Version);

/// <summary>The extras of one kind.</summary>
/// <param name="Kind">One of <see cref="GameExtras.Kinds"/>.</param>
public record GameExtra(string Kind, List<ExtraFile> Files);

/// <summary>
/// Soundtracks, manuals and the like. They lie in "extras", with one folder for each kind, such as
/// "extras/soundtrack". Upper and lower case do not matter in the names of these folders.
/// </summary>
public class GameExtras(GamesFolder folder)
{
    public const string Folder = "extras";

    /// <summary>In the order in which they are shown.</summary>
    public static readonly string[] Kinds =
        ["soundtrack", "manual", "guide", "artbook", "artwork", "wallpaper", "avatar", "poster", "map", "comic", "book", "video", "other"];

    private static readonly Dictionary<string, (string? View, string Type)> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = ("image", "image/jpeg"), [".jpeg"] = ("image", "image/jpeg"), [".png"] = ("image", "image/png"),
        [".gif"] = ("image", "image/gif"), [".webp"] = ("image", "image/webp"), [".bmp"] = ("image", "image/bmp"),
        // Browsers do not know these, but the preview does.
        [".tif"] = ("image", "image/tiff"), [".tiff"] = ("image", "image/tiff"),
        [".pdf"] = ("pdf", "application/pdf"),
        [".mp3"] = ("audio", "audio/mpeg"), [".wav"] = ("audio", "audio/wav"), [".flac"] = ("audio", "audio/flac"),
        [".ogg"] = ("audio", "audio/ogg"), [".m4a"] = ("audio", "audio/mp4"),
        [".mp4"] = ("video", "video/mp4"), [".m4v"] = ("video", "video/mp4"), [".webm"] = ("video", "video/webm"),
    };

    public static bool IsFolder(string name) => name.Equals(Folder, StringComparison.OrdinalIgnoreCase);

    /// <summary>The extras of a game by kind.</summary>
    /// <param name="game">The key of the game, see <see cref="GamesFolder"/>.</param>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    public List<GameExtra> List(string game)
    {
        var path = folder.PathOf(game);
        if (File.Exists(path))
            return [];
        var root = new DirectoryInfo(path);
        // The UI sorts the files, because it knows that "2" comes before "10".
        return [.. root.EnumerateFiles("*", GameFiles.Everything)
            .Select(f => (File: f, Parts: GameFiles.PathIn(root, f).Split('/')))
            .Select(f => (f.File, f.Parts, Place: Place(f.Parts)))
            .Where(f => f.Place is not null)
            .GroupBy(f => f.Place!.Value.Kind)
            .OrderBy(g => Array.IndexOf(Kinds, g.Key))
            .Select(g => new GameExtra(g.Key, [.. g
                .Select(f => new ExtraFile(
                    string.Join('/', f.Parts), f.File.Name, string.Join('/', f.Parts[f.Place!.Value.Depth..^1]),
                    Formats.GetValueOrDefault(f.File.Extension).View, f.File.Length, GameFiles.VersionOf(f.File)))]))];
    }

    /// <summary>Returns null if the game has no such extra. Other files of the game are not found either.</summary>
    public (FileInfo File, string Type, string? View)? Find(string game, string path)
    {
        if (Place(path.Split('/')) is null || GameFiles.Inside(new DirectoryInfo(folder.PathOf(game)), path) is not FileInfo file)
            return null;
        var (view, type) = Formats.GetValueOrDefault(file.Extension, (null, "application/octet-stream"));
        return (file, type, view);
    }

    /// <summary>The kind of a file, and how many folders in front of it belong to that and not to the group.</summary>
    private static (string Kind, int Depth)? Place(string[] parts)
    {
        if (parts.Length < 2 || !IsFolder(parts[0]) || IsJunk(parts[^1]))
            return null;
        var kind = Array.Find(Kinds, k => parts.Length > 2 && k.Equals(parts[1], StringComparison.OrdinalIgnoreCase));
        // Nothing gets lost: the name of an unknown folder becomes the group.
        return kind is null ? ("other", 1) : (kind, 2);
    }

    private static bool IsJunk(string name) =>
        name is "" || name[0] == '.' || name.ToLowerInvariant() is "thumbs.db" or "ds_store" or "desktop.ini";
}
