namespace Archieve.Server.Library;

/// <summary>The pictures in the data folder: per game one cover, a banner, a logo and numbered pictures. All of it can be fetched again.</summary>
public class PictureStore(string folder)
{
    public const long MaxBytes = 10_000_000;
    public const string Banner = "banner";
    public const string Logo = "logo";

    public static string ExtensionFor(string type) => type switch
    {
        "image/png" => ".png",
        "image/webp" => ".webp",
        _ => ".jpg",
    };

    /// <param name="name">Null for the cover.</param>
    /// <summary>Returns false if the content is not a picture that browsers show.</summary>
    public async Task<bool> SaveAsync(Guid game, byte[] content, string? name = null)
    {
        if (!IsUsable(content))
            return false;

        Directory.CreateDirectory(folder);
        // Written next to the target first, so nobody ever loads half a picture.
        var temporary = PathFor(game, name) + ".neu";
        await File.WriteAllBytesAsync(temporary, content);
        File.Move(temporary, PathFor(game, name), overwrite: true);
        return true;
    }

    public static bool IsUsable(byte[] content) => content.LongLength <= MaxBytes && TypeOf(content) is not null;

    public bool Has(Guid game, string? name = null) => File.Exists(PathFor(game, name));

    /// <summary>Removes the cover, banner, logo and pictures of a game.</summary>
    public void Delete(Guid game)
    {
        if (!Directory.Exists(folder))
            return;
        foreach (var file in Directory.EnumerateFiles(folder, $"{game}*"))
            File.Delete(file);
    }

    /// <summary>Removes one picture of a game, if it is there.</summary>
    /// <param name="name">Null for the cover.</param>
    public void Delete(Guid game, string? name)
    {
        if (Directory.Exists(folder))
            File.Delete(PathFor(game, name));
    }

    public (Stream Content, string Type)? Open(Guid game, string? name = null)
    {
        FileStream file;
        try
        {
            file = File.OpenRead(PathFor(game, name));
        }
        catch (IOException)
        {
            return null;
        }

        // The caller gets the file only if it is a picture.
        try
        {
            var start = new byte[12];
            file.ReadAtLeast(start, start.Length, throwOnEndOfStream: false);
            file.Position = 0;
            if (TypeOf(start) is { } type)
                return (file, type);
        }
        catch (Exception)
        {
            file.Dispose();
            throw;
        }
        file.Dispose();
        return null;
    }

    private string PathFor(Guid game, string? name) =>
        Path.Join(folder, name is null ? $"{game}" : $"{game}-{name}");

    // Judged by content, because a file name can promise anything.
    public static string? TypeOf(ReadOnlySpan<byte> content) => content switch
    {
        [0xFF, 0xD8, 0xFF, ..] => "image/jpeg",
        [0x89, (byte)'P', (byte)'N', (byte)'G', ..] => "image/png",
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => "image/webp",
        _ => null,
    };
}
