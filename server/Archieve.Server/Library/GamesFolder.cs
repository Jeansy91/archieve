namespace Archieve.Server.Library;

/// <summary>
/// Where the games lie: in one main folder and in any number of others. Each game has a key: the name of
/// its folder or archive, with the name of the other folder and "/" in front of it if it lies there.
/// Names cannot contain "/", so two games never share a key.
/// </summary>
/// <param name="Path">The main folder.</param>
/// <param name="More">Each folder in here holds games too. Null if there are none.</param>
public record GamesFolder(string Path, string? More)
{
    /// <summary>All folders with what the keys of their games start with.</summary>
    /// <exception cref="IOException">The list of the other folders cannot be read.</exception>
    public IEnumerable<(string Prefix, string Path)> All()
    {
        yield return ("", Path);
        if (!Directory.Exists(More))
            yield break;
        foreach (var folder in new DirectoryInfo(More).EnumerateDirectories().Where(d => d.Name[0] != '.').OrderBy(d => d.Name))
            yield return (folder.Name + "/", folder.FullName);
    }

    /// <summary>The full path of a game's folder or file.</summary>
    /// <exception cref="DirectoryNotFoundException">There are no other folders any more.</exception>
    public string PathOf(string key) => key.Contains('/')
        ? System.IO.Path.Join([More ?? throw new DirectoryNotFoundException(key), .. key.Split('/')])
        : System.IO.Path.Join(Path, key);
}
