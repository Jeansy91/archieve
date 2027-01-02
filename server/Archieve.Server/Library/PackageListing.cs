using System.IO.Compression;
using System.Text;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Readers;

namespace Archieve.Server.Library;

/// <summary>A file of a version, with what it takes to tell whether it has changed.</summary>
/// <param name="Stored">Bytes that the file takes in a ZIP, otherwise its size.</param>
/// <param name="Crc">Null for a file in a folder.</param>
public record ListedFile(long Size, long Stored, uint? Crc, DateTime? ChangedAt)
{
    public bool IsSame(ListedFile other) => Size == other.Size
        && (Crc is not null && other.Crc is not null
            ? Crc == other.Crc
            : ChangedAt is { } a && other.ChangedAt is { } b && (a - b).Duration() <= TimeSpan.FromSeconds(2));
}

/// <summary>What one package holds, as far as it matters for turning versions into updates.</summary>
public class PackageListing
{
    internal const string DeletionList = ".archieve-deleted.txt";
    internal const long MaxListBytes = 1_000_000;

    // Reading one file of a solid 7z unpacks what stands before it. Up to this much that is cheap.
    private const long MaxSolidBytes = 256_000_000;

    /// <summary>By path with "/", ignoring case.</summary>
    public Dictionary<string, ListedFile> Files { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Folders that the package names itself, also empty ones.</summary>
    public HashSet<string> Folders { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The files that an update removes.</summary>
    public List<string> Deleted { get; private set; } = [];

    public bool HasLink { get; private set; }
    public bool IsEncrypted { get; private set; }

    /// <summary>Two files whose paths differ only in case.</summary>
    public bool HasTwins { get; private set; }

    private readonly Dictionary<string, string> _spellings = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Reads only the list of files, archives are not unpacked.</summary>
    /// <exception cref="Exception">A damaged archive can make the parser fail in any way.</exception>
    public static PackageListing Read(FileSystemInfo package) => package switch
    {
        DirectoryInfo folder => OfFolder(folder),
        FileInfo archive when archive.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) => OfZip(archive),
        FileInfo archive => OfSevenZip(archive),
        _ => throw new FileNotFoundException(package.FullName),
    };

    private static PackageListing OfZip(FileInfo archive)
    {
        var listing = new PackageListing();
        using var zip = ZipFile.OpenRead(archive.FullName);
        foreach (var entry in zip.Entries)
        {
            var path = PathOf(entry.FullName);
            if (IsLink(entry.ExternalAttributes >>> 16))
                listing.HasLink = true;
            else if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
                listing.Folders.Add(path);
            else
            {
                listing.IsEncrypted |= entry.IsEncrypted;
                if (path.Equals(DeletionList, StringComparison.OrdinalIgnoreCase))
                {
                    if (!entry.IsEncrypted)
                        listing.Deleted = Deletions(entry.Open, entry.Length);
                }
                else
                    listing.Add(path, new ListedFile(
                        entry.Length, entry.CompressedLength, entry.Crc32, entry.LastWriteTime.UtcDateTime));
            }
        }
        return listing;
    }

    private static PackageListing OfSevenZip(FileInfo archive)
    {
        var listing = new PackageListing();
        using var sevenZip = SevenZipArchive.Open(archive, new ReaderOptions());
        var entries = sevenZip.Entries.ToList();
        // Otherwise the list is left out. The size of an update is an estimate anyway.
        var isCheap = !sevenZip.IsSolid || entries.Sum(e => e.Size) <= MaxSolidBytes;
        foreach (var entry in entries)
        {
            var path = PathOf(entry.Key ?? "");
            var attributes = entry.Attrib ?? 0;
            if ((attributes & 0x400) != 0 || (attributes & 0x8000) != 0 && IsLink(attributes >>> 16))
                listing.HasLink = true;
            else if (entry.IsDirectory)
                listing.Folders.Add(path);
            else
            {
                // SharpCompress calls every empty file of a 7z encrypted. It holds nothing that could be.
                listing.IsEncrypted |= entry.IsEncrypted && entry.Size > 0;
                if (path.Equals(DeletionList, StringComparison.OrdinalIgnoreCase))
                {
                    if (!entry.IsEncrypted && isCheap)
                        listing.Deleted = Deletions(entry.OpenEntryStream, entry.Size);
                }
                else
                    listing.Add(path, new ListedFile(
                        entry.Size, entry.Size, (uint)entry.Crc, entry.LastModifiedTime?.ToUniversalTime()));
            }
        }
        return listing;
    }

    private static PackageListing OfFolder(DirectoryInfo root)
    {
        // Links must show up here, and nothing that cannot be read may be left out silently.
        var all = new EnumerationOptions { IgnoreInaccessible = false, AttributesToSkip = 0 };
        var listing = new PackageListing();
        var open = new Stack<(DirectoryInfo Folder, string Prefix)>([(root, "")]);
        while (open.TryPop(out var next))
        {
            foreach (var entry in next.Folder.EnumerateFileSystemInfos("*", all))
            {
                var path = next.Prefix + entry.Name;
                if (entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    listing.HasLink = true;
                else if (entry is DirectoryInfo folder)
                {
                    listing.Folders.Add(path);
                    open.Push((folder, path + "/"));
                }
                else if (entry is FileInfo file)
                {
                    if (path.Equals(DeletionList, StringComparison.OrdinalIgnoreCase))
                        listing.Deleted = Deletions(file.OpenRead, file.Length);
                    else
                        listing.Add(path, new ListedFile(file.Length, file.Length, null, file.LastWriteTimeUtc));
                }
            }
        }
        return listing;
    }

    private void Add(string path, ListedFile file)
    {
        if (_spellings.TryAdd(path, path) is false && _spellings[path] != path)
            HasTwins = true;
        Files[path] = file;
    }

    private static bool IsLink(int unixMode) => (unixMode & 0xF000) == 0xA000;

    private static string PathOf(string name)
    {
        var parts = name.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries).Where(p => p != ".").ToList();
        // The client installs nothing of such an archive.
        return parts.Contains("..") ? throw new InvalidDataException($"The path {name} leads outside.") : string.Join('/', parts);
    }

    /// <summary>The same rules as the client's, see "parse_deletions" in "update.rs".</summary>
    internal static List<string> Deletions(Func<Stream> open, long size)
    {
        if (size > MaxListBytes)
            throw new InvalidDataException("The list of deleted files is too large.");
        using var content = new MemoryStream();
        using (var stream = open())
            stream.CopyTo(content);
        var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(content.ToArray()).TrimStart('\uFEFF');
        var paths = new List<string>();
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => !string.IsNullOrWhiteSpace(l));
        foreach (var parts in lines.Select(l => l.Split(['/', '\\']).Where(p => p != ".").ToList()))
        {
            if (parts.Count == 0 || parts.Any(p => p.Length == 0 || p[^1] is '.' or ' ' || StorageNames.IsDevice(p)
                || p.Any(c => c == ':' || char.IsControl(c))))
                throw new InvalidDataException("The list of deleted files has an invalid line.");
            paths.Add(string.Join('/', parts));
        }
        return paths;
    }
}
