namespace Archieve.Server.Data;

public class User
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Name { get; set; }

    /// <summary>Lower-case name, so "Jens" and "jens" cannot both exist.</summary>
    public required string NameKey { get; set; }

    public required string PasswordHash { get; set; }
    public bool IsAdmin { get; set; }

    /// <summary>In which language descriptions are shown: "de" or "en".</summary>
    public string DescriptionLanguage { get; set; } = "de";

    public DateTime CreatedAt { get; init; }

    public static string KeyFor(string name) => name.Trim().ToLowerInvariant();
}

/// <summary>A signed-in browser or client. Only the hash of its token is stored.</summary>
public class Session
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string TokenHash { get; init; }
    public Guid UserId { get; init; }
    public User User { get; init; } = null!;
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>A single-use link that lets someone create an account.</summary>
public class Invite
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string TokenHash { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime ExpiresAt { get; init; }
}

/// <summary>A game in one of the games folders. Each subfolder is one game.</summary>
public class Game
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required string Title { get; set; }

    /// <summary>For example "Gold Edition". Admins can change it, a scan does not.</summary>
    public string? Edition { get; set; }

    /// <summary>Key of the subfolder or archive, see <see cref="Library.GamesFolder"/>. A scan recognises the game by it.</summary>
    public required string Folder { get; set; }

    /// <summary>The versions as an admin sorted them, newest first. Null: Archieve sorts.</summary>
    public List<string>? VersionOrder { get; set; }

    /// <summary>The file that starts the game on Windows, relative with "/". Null: none chosen.</summary>
    public string? StartFileWindows { get; set; }

    /// <summary>The same for Linux.</summary>
    public string? StartFileLinux { get; set; }

    /// <summary>The same for macOS.</summary>
    public string? StartFileMac { get; set; }

    public long Size { get; set; }

    /// <summary>A scan found files from GOG, see <see cref="Library.GogCheck"/>.</summary>
    public bool IsGog { get; set; }

    public DateTime AddedAt { get; init; }

    /// <summary>
    /// The last scan did not find the folder. The entry is kept but hidden, because the cause may
    /// just be a drive that was not connected.
    /// </summary>
    public bool IsMissing { get; set; }

    /// <summary>Where the stored cover came from, or null if there is none. Changes with the picture.</summary>
    public string? CoverSource { get; set; }

    /// <summary>The same for the wide picture of the game's page.</summary>
    public string? BannerSource { get; set; }

    /// <summary>The same for the lettering of the game.</summary>
    public string? LogoSource { get; set; }

    /// <summary>When banner and logo were looked up online.</summary>
    public DateTime? ArtCheckedAt { get; set; }

    /// <summary>When the cover was looked up online, so that a miss is not repeated at every start.</summary>
    public DateTime? CoverCheckedAt { get; set; }

    /// <summary>German Markdown, as it was found online or written from what was found.</summary>
    public string? Description { get; set; }

    /// <summary>German Markdown written by an admin. Shown instead of the one above.</summary>
    public string? OwnDescription { get; set; }

    /// <summary>The same as <see cref="Description"/> in English.</summary>
    public string? DescriptionEn { get; set; }

    /// <summary>The same as <see cref="OwnDescription"/> in English.</summary>
    public string? OwnDescriptionEn { get; set; }

    /// <summary>Which <see cref="Library.IDescriptionWriter"/> wrote the texts, or null for the cleaned texts of a store.</summary>
    public string? DescriptionBy { get; set; }

    /// <summary>Where the texts came from, for example "steam:400 wikipedia:de:Portal".</summary>
    public string? DescriptionSources { get; set; }

    /// <summary>When all sources were asked for texts in both languages.</summary>
    public DateTime? TextsCheckedAt { get; set; }

    /// <summary>When the writer was last done with the game, even if it wrote nothing.</summary>
    public DateTime? WriterCheckedAt { get; set; }

    /// <summary>An admin wants the writer to write the texts again.</summary>
    public bool WritingRequested { get; set; }

    public string? Genre { get; set; }
    public string? Developer { get; set; }
    public int? Year { get; set; }

    /// <summary>How many numbered pictures are stored for the game's page.</summary>
    public int PictureCount { get; set; }

    /// <summary>Where they came from, or null if there are none. Changes with the pictures.</summary>
    public string? PicturesSource { get; set; }

    /// <summary>Which state of "game.nfo" the database knows, see <see cref="Library.GameMedia"/>.</summary>
    public string? NfoVersion { get; set; }

    /// <summary>Where the details above came from, or null if there are none.</summary>
    public string? DetailsSource { get; set; }

    public DateTime? DetailsCheckedAt { get; set; }
}
