namespace Archieve.Server.Library;

/// <summary>One file of a package that a client can download.</summary>
/// <param name="Path">Relative to the package, with "/" between folders.</param>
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

    /// <summary>The files of a game that lies unpacked in its folder, without extras.</summary>
    public static IEnumerable<FileInfo> LooseFiles(DirectoryInfo root) =>
        root.EnumerateFiles("*", Everything).Where(f => !GamePackages.IsExtra(PathIn(root, f).Split('/')[0]));

    /// <summary>The files of one package of a game.</summary>
    /// <param name="game">The key of the game, see <see cref="GamesFolder"/>.</param>
    /// <param name="package">See <see cref="GamePackage.Name"/>.</param>
    /// <returns>Null if the game has no such package.</returns>
    /// <exception cref="IOException">The game is not there at the moment.</exception>
    public List<GameFile>? List(string game, string package)
    {
        var path = folder.PathOf(game);
        if (!File.Exists(path) && !Directory.Exists(path))
            throw new DirectoryNotFoundException(path);
        if (Locate(game, package) is not { } found)
            return null;
        if (found is FileInfo archive)
            return GamePackages.IsArchive(archive.Name) ? [new GameFile(archive.Name, archive.Length, VersionOf(archive))] : null;

        var root = (DirectoryInfo)found;
        return [.. (package == "" ? LooseFiles(root) : root.EnumerateFiles("*", Everything))
            .Select(f => new GameFile(PathIn(root, f), f.Length, VersionOf(f)))
            .OrderBy(f => f.Path, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Opens a file for a download, others may still change or delete it. The caller disposes the stream,
    /// which "Results.File" does after sending it.
    /// </summary>
    public static FileStream OpenShared(FileInfo file) =>
        new(file.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, useAsync: true);

    /// <summary>Returns null if the package has no such file.</summary>
    public FileInfo? Find(string game, string package, string path) => Locate(game, package) switch
    {
        FileInfo archive => path == archive.Name ? archive : null,
        DirectoryInfo root => Inside(root, path) as FileInfo,
        _ => null,
    };

    private FileSystemInfo? Locate(string game, string package)
    {
        var path = folder.PathOf(game);
        if (new FileInfo(path) is { Exists: true } archive)
            return package == archive.Name ? archive : null;
        var root = new DirectoryInfo(path);
        if (package == "")
            return root;
        return package.Contains('/') ? null : Inside(root, package);
    }

    /// <summary>Finds a file or folder without ever leaving `root`, not even through a link.</summary>
    public static FileSystemInfo? Inside(DirectoryInfo root, string path)
    {
        FileSystemInfo current = root;
        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or ".." || part.Contains('\0') || part.Contains(Path.DirectorySeparatorChar)
                || part.Contains(Path.VolumeSeparatorChar) && OperatingSystem.IsWindows())
                return null;
            var next = Path.Join(current.FullName, part);
            current = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (!current.Exists || current.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return null;
        }
        return current;
    }

    /// <summary>
    /// Checks the path of a start file, as an admin or "game.nfo" names it. It must stay inside the game on every
    /// system, but need not exist: it may lie inside an archive.
    /// </summary>
    /// <param name="path">With "/", or null if the input is empty.</param>
    public static bool TryStartFile(string? input, out string? path)
    {
        var value = input?.Trim().Replace('\\', '/') ?? "";
        path = null;
        if (value == "")
            return true;
        if (value.Length > 1000 || value.Any(c => char.IsControl(c) || c == ':')
            || value.Split('/').Any(part => part is "" || part[0] == ' ' || part[^1] is '.' or ' '))
            return false;
        path = value;
        return true;
    }

    public static string PathIn(DirectoryInfo root, FileInfo file) =>
        Path.GetRelativePath(root.FullName, file.FullName).Replace(Path.DirectorySeparatorChar, '/');

    public static string VersionOf(FileInfo file) => $"{file.Length:x}-{file.LastWriteTimeUtc.Ticks:x}";
}
