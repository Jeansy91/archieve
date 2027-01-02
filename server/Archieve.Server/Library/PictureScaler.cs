using NetVips;

namespace Archieve.Server.Library;

/// <summary>Makes downloaded pictures that are too large to be stored smaller.</summary>
public static class PictureScaler
{
    private const int MaxSide = 3840;
    private const long MaxPixels = 100_000_000;

    // A large picture needs a lot of memory.
    private static readonly SemaphoreSlim Slots = new(2);

    /// <summary>
    /// The picture as WebP of at most 3840 pixels wide or high. Null if it is no picture that can be read, has too many
    /// pixels or is still over <see cref="PictureStore.MaxBytes"/>.
    /// </summary>
    public static async Task<byte[]?> ShrinkAsync(byte[] content, CancellationToken ct)
    {
        if (PictureStore.TypeOf(content) is null)
            return null;
        await Slots.WaitAsync(ct);
        try
        {
            return await Task.Run(() =>
            {
                // Only the header is read here, the pixels are not decoded yet.
                using (var header = Image.NewFromBuffer(content))
                {
                    if ((long)header.Width * header.Height > MaxPixels)
                        return null;
                }
                using var picture = Image.ThumbnailBuffer(content, MaxSide, height: MaxSide, size: Enums.Size.Down);
                var smaller = picture.WebpsaveBuffer(q: 90);
                return smaller.LongLength <= PictureStore.MaxBytes ? smaller : null;
            }, ct);
        }
        catch (VipsException)
        {
            return null;
        }
        finally
        {
            Slots.Release();
        }
    }
}
