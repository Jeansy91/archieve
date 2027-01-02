using System.Text.Json;

namespace Archieve.Server.Library;

/// <summary>The rules that the check of the games folders goes by.</summary>
/// <param name="Format">One of <see cref="StorageSettings.Formats"/>.</param>
/// <param name="Incremental">Newer versions should only be stored as updates.</param>
/// <param name="MinSaving">Percent that an update has to save to be worth it.</param>
/// <param name="FolderPattern">See <see cref="StorageNames.FolderName"/>. Null: folder names are not checked.</param>
public record StorageRules(string Format, bool Incremental, int MinSaving, string? FolderPattern);

/// <summary>How versions should be stored in the games folders, in "storage.json" in the data folder.</summary>
public class StorageSettings
{
    public const string AnyFormat = "any";
    public const string Unpacked = "folder";
    public static readonly string[] Formats = [AnyFormat, "7z", "zip", Unpacked];
    private static readonly int[] Savings = [10, 30, 50];

    public static readonly StorageRules Defaults = new(AnyFormat, false, 30, "{Titel} [{Edition}] ({Jahr})");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly string _file;
    private readonly Lock _lock = new();
    private volatile StorageRules _current = Defaults;

    public StorageSettings(string file, ILogger<StorageSettings> logger)
    {
        _file = file;
        try
        {
            if (!File.Exists(file))
                return;
            if (JsonSerializer.Deserialize<StorageRules>(File.ReadAllText(file), Json) is { } read && Problem(read) is null)
                _current = read;
            else
                logger.LogError("{File} holds no valid rules. The defaults apply until they are saved again.", file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogError(e, "{File} cannot be read. The defaults apply until the rules are saved again.", file);
        }
    }

    public StorageRules Current => _current;

    /// <summary>Why these rules cannot be used, in German, or null.</summary>
    public static string? Problem(StorageRules rules)
    {
        if (!Formats.Contains(rules.Format))
            return "Wähle als Format „beliebig“, 7z, ZIP oder unkomprimiert.";
        if (!Savings.Contains(rules.MinSaving))
            return "Wähle 10, 30 oder 50 Prozent als Mindestersparnis.";
        return rules.FolderPattern is { } pattern ? StorageNames.PatternProblem(pattern) : null;
    }

    public void Save(StorageRules rules)
    {
        lock (_lock)
        {
            // Written next to the target first, so that a crash never leaves half a file.
            var draft = _file + ".tmp";
            File.WriteAllText(draft, JsonSerializer.Serialize(rules, Json));
            File.Move(draft, _file, overwrite: true);
            _current = rules;
        }
    }
}
