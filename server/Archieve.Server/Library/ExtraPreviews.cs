using System.Security.Cryptography;
using System.Text;
using NetVips;

namespace Archieve.Server.Library;

/// <summary>Smaller versions of pictures, because an original can have more than 100 MB.</summary>
public class ExtraPreviews(string folder, ILogger<ExtraPreviews> logger)
{
    private const int Small = 480;
    private const int Large = 2560;

    // A large picture needs a lot of memory, and a page asks for many at once.
    private readonly SemaphoreSlim _slots = new(2);

    /// <summary>The preview as WebP, for music the cover inside the file. Null if the file is no picture that can be read.</summary>
    public async Task<byte[]?> GetAsync(FileInfo file, bool isMusic, bool large, CancellationToken ct)
    {
        // Only the small ones are stored: there are many on a page and they take little space.
        var stored = Path.Combine(folder, Convert.ToHexStringLower(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{file.FullName}|{GameFiles.VersionOf(file)}"))) + ".webp");
        if (!large && File.Exists(stored))
            return await File.ReadAllBytesAsync(stored, ct);

        await _slots.WaitAsync(ct);
        try
        {
            var size = large ? Large : Small;
            var content = await Task.Run(() =>
            {
                byte[]? cover = null;
                if (isMusic && (cover = SongTags.PictureIn(file)) is null)
                    return null;
                using var picture = cover is null
                    ? Image.Thumbnail(file.FullName, size, height: size, size: Enums.Size.Down)
                    : Image.ThumbnailBuffer(cover, size, height: size, size: Enums.Size.Down);
                return picture.WebpsaveBuffer(q: large ? 88 : 78);
            }, ct);
            if (!large && content is not null)
            {
                Directory.CreateDirectory(folder);
                var temporary = $"{stored}.{Guid.NewGuid():N}";
                await File.WriteAllBytesAsync(temporary, content, CancellationToken.None);
                File.Move(temporary, stored, overwrite: true);
            }
            return content;
        }
        catch (VipsException e)
        {
            logger.LogWarning(e, "There is no preview of {File}.", file.FullName);
            return null;
        }
        finally
        {
            _slots.Release();
        }
    }
}
