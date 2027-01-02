using System.Text.Json;

namespace Archieve.Server.Library;

/// <summary>The rules that the check of the games folders goes by.</summary>
/// <param name="Format">One of <see cref="StorageSettings.Formats"/>.</param>
/// <param name="Incremental">Newer versions should only be stored as updates.</param>
/// <param name="MinSaving">Percent that an update has to save to be worth it.</param>
/// <param name="FolderPattern">See <see cref="StorageNames.FolderName"/>. Null: folder names are not checked.</param>
public record StorageRules(string Format, bool Incremental, int MinSaving, string? FolderPattern);

/// <summary>How 7-Zip packs the updates that Archieve makes.</summary>
/// <param name="Level">1, 3, 5, 7 or 9.</param>
/// <param name="DictionaryMb">Only for 7z, as are the word size and "solid".</param>
public record PackSettings(int Level, int DictionaryMb, int WordSize, bool Solid, int Threads)
{
    public static readonly PackSettings Defaults = new(5, 32, 32, true, 2);
    public static readonly int[] Levels = [1, 3, 5, 7, 9];
    public static readonly int[] Dictionaries = [1, 2, 4, 8, 16, 32, 64, 128, 256, 512, 1024, 1536, 2048, 3072, 3840];

    /// <summary>The dictionary that content of this size needs at most.</summary>
    public int DictionaryFor(long contentBytes) =>
        Math.Min(DictionaryMb, Dictionaries.FirstOrDefault(d => d * 1048576L >= contentBytes, Dictionaries[^1]));

    /// <summary>
    /// Bytes that packing takes at most, measured with 7-Zip. Two threads work on one block. From four on, several
    /// blocks of four dictionaries each are packed at once and have to be held too. The web app shows the same.
    /// </summary>
    public long MemoryFor(int dictionaryMb, long contentBytes)
    {
        var blocks = Math.Clamp((contentBytes - 1) / (4 * dictionaryMb * 1048576L) + 1, 1, Math.Max(1, Threads / 2));
        return 300 * 1048576L + blocks * (long)((blocks == 1 ? 10.5 : 18) * dictionaryMb * 1048576);
    }
}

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
    private volatile PackSettings _packing = PackSettings.Defaults;

    // The file holds the rules and, next to them, how to pack.
    private record Stored(string Format, bool Incremental, int MinSaving, string? FolderPattern, PackSettings? Packing);

    public StorageSettings(string file, ILogger<StorageSettings> logger)
    {
        _file = file;
        try
        {
            if (!File.Exists(file))
                return;
            var text = File.ReadAllText(file);
            if (JsonSerializer.Deserialize<StorageRules>(text, Json) is { } read && Problem(read) is null)
            {
                _current = read;
                if (JsonSerializer.Deserialize<Stored>(text, Json)?.Packing is { } packing && Problem(packing) is null)
                    _packing = packing;
            }
            else
                logger.LogError("{File} holds no valid rules. The defaults apply until they are saved again.", file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogError(e, "{File} cannot be read. The defaults apply until the rules are saved again.", file);
        }
    }

    public StorageRules Current => _current;

    /// <summary>Not part of the rules: changing it does not call for another check.</summary>
    public PackSettings Packing => _packing;

    /// <summary>Why Archieve cannot pack like this, in German, or null.</summary>
    public static string? Problem(PackSettings packing)
    {
        if (!PackSettings.Levels.Contains(packing.Level))
            return "Wähle 1, 3, 5, 7 oder 9 als Kompressionsstufe.";
        if (!PackSettings.Dictionaries.Contains(packing.DictionaryMb))
            return "Wähle eine der angebotenen Wörterbuchgrößen.";
        if (packing.WordSize is < 5 or > 273)
            return "Die Wortgröße muss zwischen 5 und 273 liegen.";
        return packing.Threads is < 1 or > 64 ? "Wähle 1 bis 64 Threads." : null;
    }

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
            Write(rules, _packing);
    }

    public void Save(PackSettings packing)
    {
        lock (_lock)
            Write(_current, packing);
    }

    private void Write(StorageRules rules, PackSettings packing)
    {
        // Written next to the target first, so that a crash never leaves half a file.
        var draft = _file + ".tmp";
        var stored = new Stored(rules.Format, rules.Incremental, rules.MinSaving, rules.FolderPattern, packing);
        File.WriteAllText(draft, JsonSerializer.Serialize(stored, Json));
        File.Move(draft, _file, overwrite: true);
        (_current, _packing) = (rules, packing);
    }
}
