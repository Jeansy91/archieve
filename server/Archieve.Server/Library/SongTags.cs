using System.Collections.Concurrent;
using ATL;

namespace Archieve.Server.Library;

/// <summary>The tags of one music file.</summary>
/// <param name="Path">The path of the <see cref="ExtraFile"/>.</param>
/// <param name="Title">Null, like everything else, if the file does not say.</param>
/// <param name="Seconds">How long it plays. 0 if unknown.</param>
public record Song(string Path, string? Title, string? Artist, string? Album, int? Disc, int? Number, int Seconds, bool HasPicture);

/// <summary>What music files say about themselves.</summary>
public class SongTags(ILogger<SongTags> logger)
{
    // The library fills its lists of formats without protecting them, so it only reads one file at a time.
    private static readonly Lock Library = new();

    // Reading a whole album over the network takes a moment, so it happens once.
    private readonly ConcurrentDictionary<(string File, string Version), Song> _known = new();

    public Task<Song[]> ReadAsync(IEnumerable<(string Path, FileInfo File)> files, CancellationToken ct) =>
        Task.Run(() => files
            .Select(f =>
            {
                ct.ThrowIfCancellationRequested();
                return _known.GetOrAdd((f.File.FullName, GameFiles.VersionOf(f.File)), _ => Read(f.Path, f.File));
            })
            .ToArray(), ct);

    /// <summary>The picture inside the file, mostly the cover of the album.</summary>
    public static byte[]? PictureIn(FileInfo file)
    {
        lock (Library)
        {
            return new Track(file.FullName).EmbeddedPictures is [var first, ..] pictures
                ? (pictures.FirstOrDefault(p => p.PicType == PictureInfo.PIC_TYPE.Front) ?? first).PictureData
                : null;
        }
    }

    private Song Read(string path, FileInfo file)
    {
        try
        {
            using var _ = Library.EnterScope();
            var track = new Track(file.FullName);
            // The library gives the name of the file if there is no title.
            var title = track.Title == Path.GetFileNameWithoutExtension(file.Name) ? null : track.Title;
            return new Song(
                path, Text(title), Text(track.Artist), Text(track.Album), Positive(track.DiscNumber), Positive(track.TrackNumber),
                Math.Max(0, track.Duration), track.EmbeddedPictures.Count > 0);
        }
        // Whatever is wrong with one file must not hide the others.
        catch (Exception e)
        {
            logger.LogWarning(e, "The tags of {File} cannot be read.", file.FullName);
            return new Song(path, null, null, null, null, null, 0, false);
        }
    }

    private static string? Text(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static int? Positive(int? value) => value > 0 ? value : null;
}
