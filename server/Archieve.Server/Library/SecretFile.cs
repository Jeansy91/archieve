using System.Text.Json;

namespace Archieve.Server.Library;

/// <summary>A JSON file in the data folder that holds a secret.</summary>
internal static class SecretFile
{
    // Written next to the target first, so that a crash never leaves half a file. Only Archieve's user may read it.
    public static void Write<T>(string file, T content, JsonSerializerOptions json)
    {
        var draft = file + ".tmp";
        File.Delete(draft);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(draft, options))
            JsonSerializer.Serialize(stream, content, json);
        File.Move(draft, file, overwrite: true);
    }
}
