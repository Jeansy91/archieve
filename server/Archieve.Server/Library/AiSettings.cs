using System.Text.Json;

namespace Archieve.Server.Library;

/// <param name="Provider">One of <see cref="AiSettings.Providers"/>, or null if no AI writes.</param>
/// <param name="Address">Only for "other".</param>
public record AiConfig(string? Provider, string? Address, string Model, string? Key)
{
    public static readonly AiConfig Off = new(null, null, "", null);

    public bool IsComplete => Provider is not null && Model != "" && (Key is not null || Provider == AiSettings.Other);

    // Never the key, also if somebody logs the whole record.
    public override string ToString() => $"{Provider} {Model}";
}

/// <summary>
/// Which AI writes the descriptions, in "ai.json" in the data folder. Not in the database, because that one is
/// backed up and copied around, and the key must stay here.
/// </summary>
public class AiSettings
{
    public const string Claude = "claude";
    public const string OpenAi = "openai";
    public const string Gemini = "gemini";
    public const string Other = "other";
    public static readonly string[] Providers = [Claude, OpenAi, Gemini, Other];

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly Lock _lock = new();
    private volatile AiConfig _current = AiConfig.Off;
    private volatile int _revision;

    public AiSettings(string file, ILogger<AiSettings> logger)
    {
        _file = file;
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<AiConfig>(File.ReadAllText(file), Json) is { } read
                && (read.Provider is null || Providers.Contains(read.Provider)))
                _current = read with { Model = read.Model ?? "" };
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Without the exception, which could quote the content.
            logger.LogError("{File} cannot be read ({Reason}). No AI writes until it is saved again.", file, e.GetType().Name);
        }
    }

    public AiConfig Current => _current;

    /// <summary>Changes with every saving.</summary>
    public int Revision => _revision;

    /// <summary>Null from `change` leaves everything as it is.</summary>
    public void Change(Func<AiConfig, AiConfig?> change)
    {
        lock (_lock)
        {
            if (change(_current) is not { } next)
                return;
            Write(next);
            _current = next;
            _revision++;
        }
    }

    // Written next to the target first, so that a crash never leaves half a file. Only Archieve's user may read it.
    private void Write(AiConfig config)
    {
        var draft = _file + ".tmp";
        File.Delete(draft);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(draft, options))
            JsonSerializer.Serialize(stream, config, Json);
        File.Move(draft, _file, overwrite: true);
    }
}
