using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Archieve.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace Archieve.Server.Library;

/// <summary>What lies next to the game's own files: "game.nfo", "cover", "banner", "logo" and "Screenshots".</summary>
/// <param name="Nfo">Null if there is none.</param>
public record MediaFiles(FileInfo? Nfo, FileInfo? Cover, FileInfo? Banner, FileInfo? Logo, List<FileInfo> Screenshots)
{
    public long Size => new[] { Nfo, Cover, Banner, Logo }.Concat(Screenshots).Sum(f => f?.Length ?? 0);
}

/// <summary>
/// Whose the pictures of a kind in the folder are: none or only such that Archieve wrote and nobody changed, some of
/// unknown origin, or some that are surely the user's.
/// </summary>
public enum PictureState { Free, Unknown, Own }

/// <summary>
/// Keeps the details and pictures of a game in its folder, so that the database and the data folder can be built again
/// from there. What lies in the folder counts. Files that others put there are never replaced.
/// </summary>
public partial class GameMedia(
    GamesFolder folder, PictureStore store, GamePackages packages, StartGuessSignal guesses, TimeProvider time,
    ILogger<GameMedia> logger)
{
    public const string NfoName = "game.nfo";
    private const string Screenshots = "Screenshots";
    public const int MaxScreenshots = 12;
    public const string FromFolder = "folder:";

    private static readonly string[] PictureExtensions = [".jpg", ".jpeg", ".png", ".webp"];

    private static readonly EnumerationOptions OwnFiles = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
    };

    public const string CoverKind = "cover";
    public const string ScreenshotKind = "screenshots";

    public static readonly string[] Kinds = [CoverKind, PictureStore.Banner, PictureStore.Logo, ScreenshotKind];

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
    /// Every picture in the folder that Archieve shows, by kind: "cover" (also "folder"), "banner", "logo" and
    /// "screenshots". With the name as the record of written pictures knows it.
    /// </summary>
    private List<(string Kind, string Name, FileInfo File)> PicturesOf(Game game)
    {
        var path = folder.PathOf(game.Folder);
        var found = new List<(string, string, FileInfo)>();
        try
        {
            if (new FileInfo(path) is { Exists: true } archive)
            {
                var files = Find(archive, Neighbours(archive.Directory!));
                Add(CoverKind, files.Cover);
                Add(PictureStore.Banner, files.Banner);
                Add(PictureStore.Logo, files.Logo);
                foreach (var shot in files.Screenshots)
                    Add(ScreenshotKind, shot);
            }
            else
            {
                var root = new DirectoryInfo(path);
                foreach (var file in root.EnumerateFiles("*", OwnFiles).Where(IsPicture))
                    Add(NameOf(file).ToLowerInvariant() switch
                    {
                        "cover" or "folder" => CoverKind,
                        "banner" => PictureStore.Banner,
                        "logo" => PictureStore.Logo,
                        _ => null,
                    }, file);
                foreach (var directory in root.EnumerateDirectories("*", OwnFiles)
                    .Where(d => d.Name.Equals(Screenshots, StringComparison.OrdinalIgnoreCase)))
                    foreach (var file in directory.EnumerateFiles("*", OwnFiles).Where(f => f.Name[0] != '.' && IsPicture(f)))
                        Add(ScreenshotKind, file, $"{directory.Name}/{file.Name}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "The folder of {Game} cannot be read.", game.Title);
        }
        return found;

        void Add(string? kind, FileInfo? file, string? name = null)
        {
            if (kind is not null && file is not null)
                found.Add((kind, name ?? file.Name, file));
        }
    }

    // Null: Archieve did not write it, as far as it knows. False: it did, but somebody changed the file since.
    private static bool? IsUnchanged(Game game, string name, FileInfo file)
    {
        var records = game.WrittenPictures?.Select(w => w.Split('|')).Where(w => w.Length == 3 && w[0] == name).ToList();
        if (records is not { Count: > 0 })
            return null;
        try
        {
            return records.Any(r => r[1] == $"{file.Length}" && r[2] == HashOf(File.ReadAllBytes(file.FullName)));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static string HashOf(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content))[..12];

    /// <summary>How many pictures of which nobody knows whether the user put them there.</summary>
    public int UnknownPictures(Game game) => PicturesOf(game).Count(p => IsUnchanged(game, p.Name, p.File) is null);

    /// <summary>
    /// From now on the pictures of unknown origin that are there count as written by Archieve, because an admin said
    /// that they may be replaced. What comes or changes later is the user's.
    /// </summary>
    /// <param name="kind">Null for all kinds.</param>
    public void AdoptPictures(Game game, string? kind = null)
    {
        foreach (var (_, name, file) in PicturesOf(game)
            .Where(p => (kind is null || p.Kind == kind) && IsUnchanged(game, p.Name, p.File) is null))
        {
            try
            {
                var content = File.ReadAllBytes(file.FullName);
                game.WrittenPictures = [.. game.WrittenPictures ?? [], $"{name}|{content.Length}|{HashOf(content)}"];
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{File} cannot be read.", file.FullName);
            }
        }
    }

    /// <summary>
    /// Whether a picture of this kind from a new entry may take the place of what is there: only if Archieve wrote
    /// all of it and nobody changed it since.
    /// </summary>
    public bool MayReplace(Game game, string kind) =>
        PicturesOf(game).Where(p => p.Kind == kind).All(p => IsUnchanged(game, p.Name, p.File) == true);

    public PictureState StateOf(Game game, string kind)
    {
        var unchanged = PicturesOf(game).Where(p => p.Kind == kind).Select(p => IsUnchanged(game, p.Name, p.File)).ToList();
        return unchanged.Contains(false) ? PictureState.Own
            : unchanged.Contains(null) ? PictureState.Unknown
            : PictureState.Free;
    }

    /// <summary>Whether each picture of unknown origin of this kind is byte for byte one of these.</summary>
    public bool UnknownAreAmong(Game game, string kind, List<byte[]> pictures)
    {
        var known = pictures.Where(p => p.Length > 0).Select(HashOf).ToHashSet();
        return PicturesOf(game).Where(p => p.Kind == kind && IsUnchanged(game, p.Name, p.File) is null).All(p =>
        {
            try
            {
                return known.Contains(HashOf(File.ReadAllBytes(p.File.FullName)));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        });
    }

    /// <summary>The numbers of the screenshots in the folder, in order. Null if one is not named as Archieve does.</summary>
    public List<int>? ScreenshotNumbers(Game game)
    {
        var numbers = PicturesOf(game).Where(p => p.Kind == ScreenshotKind)
            .Select(p => ScreenshotNumber().Match(NameOf(p.File)) is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0)
            .Order().ToList();
        return numbers.Contains(0) ? null : numbers;
    }

    // "07", or "<name>-screenshot-07" next to an archive.
    [GeneratedRegex("(?:^|-screenshot-)([0-9]{2})$", RegexOptions.IgnoreCase)]
    private static partial Regex ScreenshotNumber();

    public bool HasPictures(Game game, string kind) => PicturesOf(game).Any(p => p.Kind == kind);

    /// <summary>Deletes pictures of a kind that Archieve wrote and nobody changed. Everything else stays.</summary>
    public void RemovePictures(Game game, string kind)
    {
        foreach (var (_, name, file) in PicturesOf(game).Where(p => p.Kind == kind))
        {
            if (IsUnchanged(game, name, file) != true)
                continue;
            try
            {
                file.Delete();
                game.WrittenPictures = game.WrittenPictures?.Where(w => !w.StartsWith(name + "|", StringComparison.Ordinal)).ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(e, "{File} could not be removed.", file.FullName);
            }
        }
    }

    /// <summary>
    /// Takes over what changed in the folder, then applies `change`, writes the result back and saves. All of that
    /// happens to the game as it is now: whoever waited here must not write back what it had loaded before. So
    /// changes belong into `change`, others are lost.
    /// </summary>
    /// <param name="rollback">
    /// For a `change` that also changed files. Called if the result cannot be saved, and "game.nfo" is put back.
    /// </param>
    /// <returns>False if the folder cannot be written. Everything else has happened anyway.</returns>
    public async Task<bool> UpdateAsync(
        ArchieveDb db, Game game, Func<Task>? change = null, CancellationToken ct = default, Action? rollback = null)
    {
        await _lock.WaitAsync(ct);
        try
        {
            await db.Entry(game).ReloadAsync(ct);
            var (order, hidden, start) = (game.VersionOrder, game.HiddenVersions, game.StartEntries);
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
            var nfo = rollback is null ? null : files?.Nfo;
            byte[]? before = null;
            bool startChanged, written;
            try
            {
                before = nfo is null ? null : await File.ReadAllBytesAsync(nfo.FullName, ct);
                if (!Same(order, game.VersionOrder) || !Same(hidden, game.HiddenVersions))
                    RememberPackages(db, game);
                startChanged = !Same(start, game.StartEntries) || !Same(hidden, game.HiddenVersions);
                written = files is not null && await WriteAsync(game, files);
                await db.SaveChangesAsync(ct);
            }
            catch when (rollback is not null)
            {
                rollback();
                if (before is not null)
                    await RestoreAsync(nfo!, before);
                throw;
            }
            if (startChanged)
                guesses.Wake();
            return written;
        }
        finally
        {
            _lock.Release();
        }

        static bool Same<T>(List<T>? a, List<T>? b) => (a ?? []).SequenceEqual(b ?? []);
    }

    private async Task RestoreAsync(FileInfo file, byte[] content)
    {
        try
        {
            using var stream = new MemoryStream(content);
            await ReplaceAsync(file.FullName, stream, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogError(e, "{File} could not be put back.", file.FullName);
        }
    }

    /// <summary>
    /// Renames the folder of a game, which must not be a single archive. "game.nfo" is written first: by it a scan
    /// knows the game again, even if the database is lost and the new name reads differently.
    /// </summary>
    /// <param name="move">
    /// Renames the folder and returns the new key. Called with the game as it is now, once "game.nfo" is safe.
    /// </param>
    /// <param name="moveBack">Called if the new key cannot be saved.</param>
    /// <returns>False if "game.nfo" cannot be written. Then the folder stays.</returns>
    /// <exception cref="IOException">The folder cannot be read or renamed.</exception>
    /// <exception cref="UnauthorizedAccessException">See above.</exception>
    public async Task<bool> MoveAsync(ArchieveDb db, Game game, Func<string> move, Action moveBack)
    {
        await _lock.WaitAsync();
        try
        {
            await db.Entry(game).ReloadAsync();
            var files = Find(game.Folder);
            await TakeOverAsync(game, files);
            // The file of another program is left alone and would not say which game this is.
            if (!await WriteAsync(game, files) || Find(game.Folder).Nfo is not { } nfo || GameNfo.Read(nfo)?.Id != game.Id)
                return false;
            RememberPackages(db, game);
            await db.SaveChangesAsync();
            game.Folder = move();
            try
            {
                await db.SaveChangesAsync();
            }
            catch
            {
                moveBack();
                throw;
            }
            return true;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>
    /// Refreshes what the database knows about the packages. If the folder cannot be read for the moment, it stays
    /// as it was.
    /// </summary>
    public void RememberPackages(ArchieveDb db, Game game)
    {
        try
        {
            Remember(db, game, packages.PackagesOf(game.Folder));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(e, "The folder of {Game} cannot be read.", game.Title);
        }
    }

    /// <summary>See <see cref="GamePackages.Remember"/>.</summary>
    public static void Remember(ArchieveDb db, Game game, List<GamePackage> found)
    {
        if (!GamePackages.Remember(game, found) || db.Entry(game).State != EntityState.Modified)
            return;
        // The guess may have been written since the game was loaded, so it is cleared even if it looked empty.
        db.Entry(game).Property(g => g.StartGuess).IsModified = true;
        db.Entry(game).Property(g => g.StartGuessState).IsModified = true;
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

        // Somebody deleted what was chosen, so Archieve chooses again.
        if (files.Cover is null && game.CoverSource is null && DropPick(CoverKind))
            game.CoverCheckedAt = null;
        var bannerGone = files.Banner is null && game.BannerSource is null && DropPick(PictureStore.Banner);
        var logoGone = files.Logo is null && game.LogoSource is null && DropPick(PictureStore.Logo);
        var shotsGone = files.Screenshots.Count == 0 && game.PicturesSource is null && DropPick(ScreenshotKind);
        if (bannerGone || logoGone || shotsGone)
            game.ArtCheckedAt = null;

        // After the file, which may still name them.
        OldWikipedia.Remove(game);

        bool DropPick(string kind)
        {
            if (!game.IsPicked(kind))
                return false;
            game.Picks = [.. game.Picks.Where(p => p.Kind != kind)];
            return true;
        }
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
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy);
            copy.Position = 0;
            await ReplaceAsync(target, copy, overwrite: false);
            var relative = Path.GetRelativePath(root, target).Replace('\\', '/');
            game.WrittenPictures =
            [
                .. (game.WrittenPictures ?? []).Where(w => !w.StartsWith(relative + "|", StringComparison.Ordinal)),
                $"{relative}|{copy.Length}|{HashOf(copy.ToArray())}",
            ];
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
