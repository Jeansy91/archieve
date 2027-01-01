namespace Archieve.Server.Library;

/// <summary>The pictures in the data folder: one cover per game and numbered pictures for its page.</summary>
public class PictureStore(string folder)
{
    public const long MaxBytes = 10_000_000;

    /// <summary>Returns false if the content is not a picture that browsers show.</summary>
    public async Task<bool> SaveAsync(Guid game, byte[] content, int? number = null)
    {
        if (content.LongLength > MaxBytes || TypeOf(content) is null)
            return false;

        Directory.CreateDirectory(folder);
        // Written next to the target first, so nobody ever loads half a picture.
        var temporary = PathFor(game, number) + ".neu";
        await File.WriteAllBytesAsync(temporary, content);
        File.Move(temporary, PathFor(game, number), overwrite: true);
        return true;
    }

    public (Stream Content, string Type)? Open(Guid game, int? number = null)
    {
        FileStream file;
        try
        {
            file = File.OpenRead(PathFor(game, number));
        }
        catch (IOException)
        {
            return null;
        }

        var start = new byte[12];
        file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
        file.Position = 0;
        if (TypeOf(start) is { } type)
            return (file, type);
        file.Dispose();
        return null;
    }

    private string PathFor(Guid game, int? number) =>
        Path.Combine(folder, number is null ? $"{game}" : $"{game}-{number}");

    // Judged by content, because a file name can promise anything.
    private static string? TypeOf(ReadOnlySpan<byte> content) => content switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
        _ => null,
    };
}
