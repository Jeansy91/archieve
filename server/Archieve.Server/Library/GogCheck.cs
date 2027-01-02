using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace Archieve.Server.Library;

/// <summary>Recognises games from GOG by their files. The name of the folder does not matter.</summary>
public static partial class GogCheck
{
    private const int MaxSignature = 64 * 1024;

    /// <summary>Whether the files show that the game comes from GOG.</summary>
    /// <param name="files">All files of the game, or just its archive.</param>
    public static bool IsGog(IReadOnlyCollection<FileInfo> files) =>
        // Names first, because they cost nothing.
        files.Any(f => InstalledInfo().IsMatch(f.Name) || InstallerName().IsMatch(f.Name))
        || files.Any(f => f.Extension.ToLowerInvariant() switch
        {
            ".exe" => LooksLikeSetup().IsMatch(f.Name) && IsSignedByGog(f),
            ".zip" => ContainsInfo(f),
            _ => false,
        });

    private static bool ContainsInfo(FileInfo zip)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zip.FullName);
            return archive.Entries.Any(e => InstalledInfo().IsMatch(e.Name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>
    /// Looks for the name of GOG in the signature of a program. This only sorts the library: the signature
    /// is not verified, so nothing may be trusted because of it.
    /// </summary>
    private static bool IsSignedByGog(FileInfo program)
    {
        try
        {
            using var stream = program.OpenRead();
            Span<byte> start = stackalloc byte[64];
            stream.ReadExactly(start);
            if (start[0] != 'M' || start[1] != 'Z')
                return false;
            stream.Position = BinaryPrimitives.ReadUInt32LittleEndian(start[60..]);

            // "PE", the file header (24 bytes) and the optional header, which lists where the signature is.
            Span<byte> header = stackalloc byte[24 + 152];
            stream.ReadExactly(header);
            var directories = BinaryPrimitives.ReadUInt16LittleEndian(header[24..]) == 0x20b ? 24 + 112 : 24 + 96;
            var signature = header[(directories + 4 * 8)..];
            var size = BinaryPrimitives.ReadUInt32LittleEndian(signature[4..]);
            if (header[0] != 'P' || header[1] != 'E' || size == 0)
                return false;

            stream.Position = BinaryPrimitives.ReadUInt32LittleEndian(signature);
            var bytes = new byte[Math.Min(size, MaxSignature)];
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            return Signer().IsMatch(Encoding.Latin1.GetString(bytes, 0, read));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    // Every game that was installed from GOG has such a file.
    [GeneratedRegex(@"^goggame-\d+\.(?:info|ico|hashdb|id|script)$", RegexOptions.IgnoreCase)]
    private static partial Regex InstalledInfo();

    // "setup_gothic_2_gold_2.7_(14553).exe", also if renamed to "Gothic II - Setup - v2.7_(14553).exe": the number is GOG's.
    [GeneratedRegex(@"(?<![a-z])setup(?![a-z]).*_\(\d{4,}\)\.exe$|^setup_[a-z0-9_]+_\d+(?:\.\d+)+\.exe$", RegexOptions.IgnoreCase)]
    private static partial Regex InstallerName();

    [GeneratedRegex("(?<![a-z])setup(?![a-z])", RegexOptions.IgnoreCase)]
    private static partial Regex LooksLikeSetup();

    [GeneratedRegex(@"\bGOG(?:\.com| (?:Poland |Limited|Ltd|sp\.))", RegexOptions.IgnoreCase)]
    private static partial Regex Signer();
}
