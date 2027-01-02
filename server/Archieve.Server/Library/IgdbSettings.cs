using System.Text.Json;

namespace Archieve.Server.Library;

/// <summary>The access to IGDB, which Twitch gives to an application of its developer console.</summary>
public record IgdbConfig(string? ClientId, string? ClientSecret)
{
    public static readonly IgdbConfig Off = new(null, null);

    public bool IsComplete => !string.IsNullOrEmpty(ClientId) && !string.IsNullOrEmpty(ClientSecret);

    // Never the secret, also if somebody logs the whole record.
    public override string ToString() => $"IGDB {ClientId}";
}

/// <summary>
/// The access to IGDB, in "igdb.json" in the data folder. Not in the database, because that one is backed up and
/// copied around, and the secret must stay here.
/// </summary>
public class IgdbSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly Lock _lock = new();
    private volatile IgdbConfig _current = IgdbConfig.Off;
    // Not saved: after a restart Twitch is asked once more.
    private volatile bool _refused;

    public IgdbSettings(string file, ILogger<IgdbSettings> logger)
    {
        _file = file;
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<IgdbConfig>(File.ReadAllText(file), Json) is { } read)
                _current = read;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Without the exception, which could quote the content.
            logger.LogError("{File} cannot be read ({Reason}). IGDB is not asked until it is saved again.", file, e.GetType().Name);
        }
    }

    public IgdbConfig Current => _current;

    /// <summary>Whether IGDB is asked at all.</summary>
    public bool IsConfigured => _current.IsComplete && !_refused;

    /// <summary>What admins should know, or null.</summary>
    public string? Problem => _refused ? "Twitch lehnt den Zugang ab. Prüfe Client-ID und Client-Secret." : null;

    public void Save(IgdbConfig config)
    {
        lock (_lock)
        {
            SecretFile.Write(_file, config, Json);
            _current = config;
            _refused = false;
        }
    }

    /// <summary>Twitch rejected this access. Nothing happens if another one was saved meanwhile.</summary>
    public void Refuse(IgdbConfig config)
    {
        lock (_lock)
        {
            if (config == _current)
                _refused = true;
        }
    }
}
