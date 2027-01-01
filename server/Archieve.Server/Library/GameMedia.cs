using Archieve.Server.Data;

namespace Archieve.Server.Library;

/// <summary>What lies next to the game's own files: "game.nfo", "cover", "banner", "logo" and "Screenshots".</summary>
/// <param name="Nfo">Null if there is none.</param>
public record MediaFiles(FileInfo? Nfo, FileInfo? Cover, FileInfo? Banner, FileInfo? Logo, List<FileInfo> Screenshots)
{
    public long Size => new[] { Nfo, Cover, Banner, Logo }.Concat(Screenshots).Sum(f => f?.Length ?? 0);
}

/// <summary>
/// Keeps the details and pictures of a game in its folder, so that the database and the data folder can be built again
/// from there. What lies in the folder counts. Files that others put there are never replaced.
/// </summary>
public class GameMedia(GamesFolder folder, PictureStore store, TimeProvider time, ILogger<GameMedia> logger)
{
    public const string NfoName = "game.nfo";
    private const string Screenshots = "Screenshots";
    private const int MaxScreenshots = 12;
    private const string FromFolder = "folder:";

    private static readonly string[] PictureExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private static readonly EnumerationOptions OwnFiles = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    // A scan, the background work and an admin may want to write the same file.
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>For a game with a folder of its own.</summary>
    public static MediaFiles Find(DirectoryInfo root)
    {
        var files = root.EnumerateFiles("*", OwnFiles).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
        var screenshots = root.EnumerateDirectories("*", OwnFiles)
            .Where(d => d.Name.Equals(Screenshots, StringComparison.OrdinalIgnoreCase))
            .SelectMany(d => d.EnumerateFiles("*", OwnFiles)).Where(f => f.Name[0] != '.' && IsPicture(f));
        return new MediaFiles(
            files.Find(f => f.Name.Equals(NfoName, StringComparison.OrdinalIgnoreCase)),
            Picture("cover") ?? Picture("folder"), Picture("banner"), Picture("logo"), Sorted(screenshots));

        FileInfo? Picture(string name) => files.Find(f => IsPicture(f) && NameOf(f).Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>For an archive that lies directly in a games folder. Its name then stands in front of everything.</summary>
    public static MediaFiles Find(FileInfo archive, ILookup<string, FileInfo> neighbours)
    {
        var name = NameOf(archive);
        return new MediaFiles(
            neighbours[name].FirstOrDefault(f => f.Extension.Equals(".nfo", StringComparison.OrdinalIgnoreCase)),
            Picture(name), Picture(name + "-banner"), Picture(name + "-logo"),
            Sorted(Enumerable.Range(1, MaxScreenshots).Select(n => Picture($"{name}-screenshot-{n:00}")).OfType<FileInfo>()));

        FileInfo? Picture(string wanted) => neighbours[wanted].FirstOrDefault(IsPicture);
    }

    /// <summary>The visible files of a folder by their names without extension, see above.</summary>
    public static ILookup<string, FileInfo> Neighbours(DirectoryInfo root) =>
        root.EnumerateFiles("*", OwnFiles).Where(f => f.Name[0] != '.').OrderBy(f => f.Name, StringComparer.Ordinal)
            .ToLookup(NameOf, StringComparer.OrdinalIgnoreCase);

    private static bool IsPicture(FileInfo file) => PictureExtensions.Contains(file.Extension, StringComparer.OrdinalIgnoreCase);

    private static string NameOf(FileInfo file) => Path.GetFileNameWithoutExtension(file.Name);

    private static List<FileInfo> Sorted(IEnumerable<FileInfo> files) =>
        [.. files.Where(f => f.Length <= PictureStore.MaxBytes).OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).Take(MaxScreenshots)];

    /// <summary>
    /// Takes over what changed in the folder, then applies `change` and writes the result back.
    /// The caller saves the database.
    /// </summary>
    /// <returns>False if the folder cannot be written. Everything else has happened anyway.</returns>
    public async Task<bool> UpdateAsync(Game game, Func<Task>? change = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            MediaFiles? files = null;
            try
            {
                files = Find(game.Folder);
                await TakeOverAsync(game, files);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "The folder of {Game} cannot be read.", game.Title);
            }
            if (change is not null)
                await change();
            return files is not null && await WriteAsync(game, files);
        }
        finally
        {
            _lock.Release();
        }
    }

    private MediaFiles Find(string key)
    {
        var path = folder.PathOf(key);
        return new FileInfo(path) is { Exists: true } archive
            ? Find(archive, Neighbours(archive.Directory!))
            : Find(new DirectoryInfo(path));
    }

    /// <summary>Brings the database and the data folder in line with the game's folder.</summary>
    public async Task TakeOverAsync(Game game, MediaFiles files)
    {
        if (files.Nfo is { } nfo && GameFiles.VersionOf(nfo) is var version && version != game.NfoVersion)
        {
            if (Attempt(() => GameNfo.Read(nfo), nfo) is { } content)
            {
                content.ApplyTo(game, time.GetUtcNow().UtcDateTime);
                game.NfoVersion = version;
            }
            else
                logger.LogWarning("{File} does not belong to Archieve and is left alone.", nfo.FullName);
        }

        game.CoverSource = await CopyAsync(game, game.CoverSource, [files.Cover], _ => null);
        game.BannerSource = await CopyAsync(game, game.BannerSource, [files.Banner], _ => PictureStore.Banner);
        game.LogoSource = await CopyAsync(game, game.LogoSource, [files.Logo], _ => PictureStore.Logo);
        game.PicturesSource = await CopyAsync(game, game.PicturesSource, files.Screenshots, n => $"{n}", count => game.PictureCount = count);
        if (game.PicturesSource is null)
            game.PictureCount = 0;
    }

    private static T? Attempt<T>(Func<T?> read, FileInfo file) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{file.FullName} cannot be read.", e);
        }
    }

    /// <summary>Copies pictures into the data folder if they changed, and returns what identifies them.</summary>
    private async Task<string?> CopyAsync(
        Game game, string? known, IReadOnlyList<FileInfo?> files, Func<int, string?> name, Action<int>? counted = null)
    {
        var found = files.OfType<FileInfo>().Where(f => f.Length <= PictureStore.MaxBytes).ToList();
        // What was found online stays until the folder has something better.
        var fallback = known?.StartsWith(FromFolder, StringComparison.Ordinal) == true ? null : known;
        if (found.Count == 0)
            return fallback;
        var source = SourceOf(found);
        if (known == source && store.Has(game.Id, name(0)))
            return known;

        var count = 0;
        foreach (var file in found)
        {
            try
            {
                if (await store.SaveAsync(game.Id, await File.ReadAllBytesAsync(file.FullName), name(count)))
                    count++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{File} could not be copied.", file.FullName);
            }
        }
        if (count == 0)
            return fallback;
        counted?.Invoke(count);
        return source;
    }

    private static string SourceOf(IEnumerable<FileInfo> files) =>
        FromFolder + string.Join('|', files.Select(f => $"{f.Name}:{f.Length}:{f.LastWriteTimeUtc.Ticks}"));

    private async Task<bool> WriteAsync(Game game, MediaFiles files)
    {
        var path = folder.PathOf(game.Folder);
        var isArchive = File.Exists(path);
        var root = isArchive ? Path.GetDirectoryName(path)! : path;
        var prefix = isArchive ? Path.GetFileNameWithoutExtension(path) : "";
        try
        {
            if (files.Cover is null)
                game.CoverSource = await AddAsync(game.CoverSource, null, isArchive ? prefix : "cover");
            if (files.Banner is null)
                game.BannerSource = await AddAsync(game.BannerSource, PictureStore.Banner, isArchive ? prefix + "-banner" : "banner");
            if (files.Logo is null)
                game.LogoSource = await AddAsync(game.LogoSource, PictureStore.Logo, isArchive ? prefix + "-logo" : "logo");
            if (files.Screenshots.Count == 0 && IsNew(game.PicturesSource))
            {
                var written = new List<FileInfo>();
                for (var i = 0; i < game.PictureCount; i++)
                    if (await CopyBackAsync($"{i}", isArchive ? $"{prefix}-screenshot-{i + 1:00}" : Path.Combine(Screenshots, $"{i + 1:00}")) is { } file)
                        written.Add(file);
                if (written.Count > 0)
                    game.PicturesSource = SourceOf(written);
            }
            await WriteNfoAsync(game, files.Nfo ?? new FileInfo(Path.Combine(root, isArchive ? prefix + ".nfo" : NfoName)));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Archieve cannot write into the folder of {Game}: {Reason}", game.Title, e.Message);
            return false;
        }

        static bool IsNew(string? source) => source?.StartsWith(FromFolder, StringComparison.Ordinal) == false;

        async Task<string?> AddAsync(string? source, string? stored, string name) =>
            IsNew(source) && await CopyBackAsync(stored, name) is { } file ? SourceOf([file]) : source;

        async Task<FileInfo?> CopyBackAsync(string? stored, string name)
        {
            if (store.Open(game.Id, stored) is not { } picture)
                return null;
            await using var content = picture.Content;
            var target = Path.Combine(root, name + PictureStore.ExtensionFor(picture.Type));
            // The folder of the game itself is never created: it may just be gone for the moment.
            if (Directory.Exists(root) && Path.GetDirectoryName(target) is { } parent && parent != root)
                Directory.CreateDirectory(parent);
            await ReplaceAsync(target, content, overwrite: false);
            return new FileInfo(target);
        }
    }

    private static async Task WriteNfoAsync(Game game, FileInfo file)
    {
        // Elements that other programs or people added are kept.
        if ((file.Exists ? GameNfo.Read(file) : GameNfo.Empty()) is not { } nfo)
            return;
        var content = nfo.With(game);
        var before = file.Exists ? await File.ReadAllBytesAsync(file.FullName) : null;
        if (before is null || !content.AsSpan().SequenceEqual(before))
        {
            using var stream = new MemoryStream(content);
            await ReplaceAsync(file.FullName, stream, overwrite: true);
            file.Refresh();
        }
        game.NfoVersion = GameFiles.VersionOf(file);
    }

    /// <summary>Written next to the target first, so that a crash never leaves half a file under its name.</summary>
    private static async Task ReplaceAsync(string target, Stream content, bool overwrite)
    {
        var draft = Path.Combine(Path.GetDirectoryName(target)!, $".archieve-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var file = new FileStream(draft, FileMode.CreateNew))
                await content.CopyToAsync(file);
            File.Move(draft, target, overwrite);
        }
        catch
        {
            File.Delete(draft);
            throw;
        }
    }
}
