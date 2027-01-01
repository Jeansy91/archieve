namespace Archieve.Server.Library;

/// <summary>The cover pictures, one file per game in the data folder.</summary>
public class CoverStore(string folder)
{
    public const long MaxBytes = 10_000_000;

    /// <summary>Returns false if the content is not a picture that browsers show.</summary>
    public async Task<bool> SaveAsync(Guid game, byte[] content)
    {
        if (content.LongLength > MaxBytes || TypeOf(content) is null)
            return false;

        Directory.CreateDirectory(folder);
        // Written next to the target first, so nobody ever loads half a picture.
        var temporary = PathFor(game) + ".neu";
        await File.WriteAllBytesAsync(temporary, content);
        File.Move(temporary, PathFor(game), overwrite: true);
        return true;
    }

    public (Stream Content, string Type)? Open(Guid game)
    {
        FileStream file;
        try
        {
            file = File.OpenRead(PathFor(game));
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

    private string PathFor(Guid game) => Path.Combine(folder, game.ToString());

    // Judged by content, because a file name can promise anything.
    private static string? TypeOf(ReadOnlySpan<byte> content) => content switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
        _ => null,
    };
}
