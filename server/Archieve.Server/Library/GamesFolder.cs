namespace Archieve.Server.Library;

/// <summary>
/// Where the games lie. Each one has a key: the name of its folder or archive, and "gog/" in front of it
/// if it lies in the folder for GOG. Names cannot contain "/", so the keys of both never clash.
/// </summary>
/// <param name="Gog">A second folder with games from GOG, if there is one.</param>
public record GamesFolder(string Path, string? Gog)
{
    private const string GogPrefix = "gog/";

    public static string GogKey(string name) => GogPrefix + name;

    public static bool IsGog(string key) => key.StartsWith(GogPrefix, StringComparison.Ordinal);

    /// <exception cref="DirectoryNotFoundException">The game is from GOG, but there is no folder for that any more.</exception>
    public string PathOf(string key) => IsGog(key)
        ? System.IO.Path.Combine(Gog ?? throw new DirectoryNotFoundException(key), key[GogPrefix.Length..])
        : System.IO.Path.Combine(Path, key);
}
