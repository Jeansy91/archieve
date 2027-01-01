namespace Archieve.Server.Library;

/// <param name="Path">Relative to the game, with "/" between folders.</param>
/// <param name="Version">Changes with the file, so a client knows what it has to fetch again.</param>
public record GameFile(string Path, long Size, string Version);

/// <summary>Reads the files of a game for the desktop client. Nothing outside of the game is reachable.</summary>
public class GameFiles(GamesFolder folder)
{
    /// <summary>Links inside a game are not followed: they could lead in circles or out of the folder.</summary>
    public static readonly EnumerationOptions Everything = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public bool IsArchive(string game) => File.Exists(Path.Combine(folder.Path, game));

    /// <param name="game">Name of the game's folder or archive.</param>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    public List<GameFile> List(string game)
    {
        var root = Path.Combine(folder.Path, game);
        if (new FileInfo(root) is { Exists: true } archive)
            return [new GameFile(game, archive.Length, VersionOf(archive))];
        return [.. new DirectoryInfo(root).EnumerateFiles("*", Everything)
            .Select(f => new GameFile(
                Path.GetRelativePath(root, f.FullName).Replace(Path.DirectorySeparatorChar, '/'), f.Length, VersionOf(f)))
            .OrderBy(f => f.Path, StringComparer.Ordinal)];
    }

    /// <summary>Returns null if the game has no such file.</summary>
    public FileInfo? Find(string game, string path)
    {
        var current = Path.Combine(folder.Path, game);
        if (IsArchive(game))
            return path == game ? new FileInfo(current) : null;

        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or ".." || part.Contains('\0') || part.Contains(Path.DirectorySeparatorChar)
                || part.Contains(Path.VolumeSeparatorChar) && OperatingSystem.IsWindows())
                return null;
            current = Path.Combine(current, part);
            var entry = new FileInfo(current);
            if ((!entry.Exists && !Directory.Exists(current)) || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
        }
        return new FileInfo(current) is { Exists: true } file ? file : null;
    }

    public static string VersionOf(FileInfo file) => $"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}";
}
