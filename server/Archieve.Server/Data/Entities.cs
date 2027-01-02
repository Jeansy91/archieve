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

    /// <summary>Base32 secret of the two-factor sign-in, null while it is off.</summary>
    public string? TotpSecret { get; set; }

    /// <summary>The time step of the last accepted code, so that none is accepted twice.</summary>
    public long? TotpLastStep { get; set; }

    public static string KeyFor(string name) => name.Trim().ToLowerInvariant();
}

/// <summary>Replaces a time-based code once, for a lost phone. Only its hash is stored.</summary>
public class RecoveryCode
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }
    public required string CodeHash { get; init; }
}

/// <summary>A passkey (WebAuthn) that signs in without password and code.</summary>
public class Passkey
{
    public const int MaxName = 40;
    public const int MaxPerUser = 20;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }
    public required byte[] CredentialId { get; init; }

    /// <summary>In COSE format.</summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>The authenticator's counter, which stays 0 for many of them.</summary>
    public long SignCount { get; set; }

    /// <summary>The page it was made on, as browsers send it in "Origin". It works under no other one.</summary>
    public required string Origin { get; init; }

    public required string Name { get; init; }
    public DateTime CreatedAt { get; init; }
    public DateTime? LastUsedAt { get; set; }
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

/// <summary>One way to start a game, for example the expansion or the map editor.</summary>
/// <param name="System">"windows", "linux" or "mac".</param>
/// <param name="Path">Relative to the installed game, with "/".</param>
/// <param name="Name">Null: the UI shows the name of the file.</param>
public record StartEntry(string System, string Path, string? Name = null, string? Arguments = null)
{
    public const int MaxName = 60;
    public const int MaxArguments = 1000;
}

/// <summary>An entry online that a game takes texts or pictures from, besides what it is called and where it is.</summary>
/// <param name="Source">See <see cref="Game.DetailsSource"/>.</param>
/// <param name="Name">What the entry is called, if known.</param>
public record GameLink(string Source, string? Name, string? Address);

/// <summary>A picture that an admin chose by hand.</summary>
/// <param name="Kind">See <see cref="Library.GameMedia.Kinds"/>.</param>
/// <param name="Id">See <see cref="Library.PictureOffer"/>.</param>
public record PicturePick(string Kind, string Id);

/// <summary>A version that an admin does not offer, see <see cref="Library.GameVersion"/>.</summary>
/// <param name="System">"windows", "linux" or "mac".</param>
/// <param name="Version">Null for the version whose name tells none.</param>
public record HiddenVersion(string System, string? Version);

/// <summary>A version that was renamed, so that an installed one is still known by its old name.</summary>
/// <param name="System">"windows", "linux" or "mac".</param>
public record RenamedVersion(string System, string Old, string New);

/// <summary>A system with an offered version, and the package that its newest one ends with.</summary>
/// <param name="Package">See <see cref="Library.GamePackage.Name"/>.</param>
public record OfferedSystem(string System, string Package);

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

    /// <summary>
    /// What can be started, the first entry of each system is the default. Always replaced as a whole, never
    /// changed in place.
    /// </summary>
    public List<StartEntry> StartEntries { get; set; } = [];

    /// <summary>The versions that are not offered. Always replaced as a whole.</summary>
    public List<HiddenVersion> HiddenVersions { get; set; } = [];

    /// <summary>Former names of versions, each leading to the current one. Always replaced as a whole.</summary>
    public List<RenamedVersion> RenamedVersions { get; set; } = [];

    /// <summary>
    /// The systems with an offered version, windows first. Only a cache of the folder, like <see cref="HasHidden"/>,
    /// see <see cref="Library.GamePackages.Remember"/>.
    /// </summary>
    public List<OfferedSystem> Offered { get; set; } = [];

    /// <summary>At least one of the versions that are there is hidden.</summary>
    public bool HasHidden { get; set; }

    /// <summary>
    /// Changes with the packages, their order and what is hidden. Null: nobody has looked into the folder yet.
    /// </summary>
    public string? PackagesKey { get; set; }

    /// <summary>The program that is clearly the right one to start, see <see cref="Library.StartGuesser"/>.</summary>
    public string? StartGuess { get; set; }

    /// <summary>Null not looked for yet, "clear", or why there is no guess: "several", "none" or "unreadable".</summary>
    public string? StartGuessState { get; set; }

    /// <summary>An entry online was found or chosen, or an admin said that there is none.</summary>
    public bool IsAssigned => MatchState is "sure" or "manual" or "none";

    /// <summary>
    /// The library shows the game: it is assigned and there is something to start in a version that is offered.
    /// </summary>
    public bool IsReady => IsAssigned && StartEntries.Any(e => Offered.Any(o => o.System == e.System));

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

    /// <summary>Where the texts came from, for example "steam:400 gog:9".</summary>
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

    /// <summary>
    /// The pictures are still from the time when only the first was loaded in full size. Cleared once they are replaced
    /// or found not replaceable.
    /// </summary>
    public bool SmallPictures { get; set; }

    /// <summary>
    /// The game had pictures before SteamGridDB came first. Its cover, banner and logo give way to those of SteamGridDB
    /// once, see <see cref="Library.DetailsFetcher"/>. Stays set while there is no key or SteamGridDB does not answer.
    /// </summary>
    public bool AwaitsGridPictures { get; set; }

    /// <summary>Which state of "game.nfo" the database knows, see <see cref="Library.GameMedia"/>.</summary>
    public string? NfoVersion { get; set; }

    /// <summary>
    /// The entry online that the game belongs to, such as "steam:400", "gog:9" or "igdb:1", or null. It leads
    /// the texts and alone gives genre, developer and year. See also <see cref="MoreTexts"/> and
    /// <see cref="PictureEntries"/>.
    /// </summary>
    public string? DetailsSource { get; set; }

    /// <summary>
    /// How sure that entry is: null not looked up yet, "sure" proven, "unsure" a guess or nothing found, "manual"
    /// chosen by an admin, "none" an admin said that there is none. See <see cref="Library.GameMatcher"/>.
    /// </summary>
    public string? MatchState { get; set; }

    /// <summary>What the entry is called.</summary>
    public string? MatchName { get; set; }

    /// <summary>Its web page.</summary>
    public string? MatchAddress { get; set; }

    /// <summary>
    /// Further entries for texts, after the leading one. Like <see cref="PictureEntries"/> always replaced as a whole,
    /// never changed in place.
    /// </summary>
    public List<GameLink> MoreTexts { get; set; } = [];

    /// <summary>Entries for pictures, best first. Empty: the pictures follow the entries of the texts.</summary>
    public List<GameLink> PictureEntries { get; set; } = [];

    /// <summary>The most entries that texts and pictures each can have.</summary>
    public const int MaxEntries = 5;

    /// <summary>The entries of the texts, the leading one first.</summary>
    public List<GameLink> TextLinks() => DetailsSource is { } source
        ? [new(source, MatchName, MatchAddress), .. MoreTexts.Where(l => l.Source != source)]
        : [];

    /// <summary>The entries of the pictures, best first.</summary>
    public List<GameLink> PictureLinks() => PictureEntries.Count > 0 ? PictureEntries : TextLinks();

    /// <summary>
    /// What an admin chose picture by picture, screenshots in their order. Archieve never swaps these by itself.
    /// Always replaced as a whole.
    /// </summary>
    public List<PicturePick> Picks { get; set; } = [];

    public bool IsPicked(string kind) => Picks.Any(p => p.Kind == kind);

    /// <summary>What was found online, to recognise what somebody changed since.</summary>
    public string? FoundGenre { get; set; }

    public string? FoundDeveloper { get; set; }
    public int? FoundYear { get; set; }

    /// <summary>The entry was changed in "game.nfo", what belongs to the old one still has to go.</summary>
    public bool ReloadRequested { get; set; }

    /// <summary>The same for the entries of the pictures alone.</summary>
    public bool PicturesReloadRequested { get; set; }

    /// <summary>Pictures of unknown origin give way to those of the new entry, once it delivered them.</summary>
    public bool ReplacePictures { get; set; }

    /// <summary>The pictures that Archieve wrote into the folder, as "name|size|hash". Only those are ever deleted.</summary>
    public List<string>? WrittenPictures { get; set; }

    public DateTime? DetailsCheckedAt { get; set; }
}

/// <summary>A game that users miss in the library, as a shop knows it. See <see cref="Library.WishList"/>.</summary>
public class Wish
{
    public const string Open = "open";
    public const string Accepted = "accepted";
    public const string Declined = "declined";
    public const string Done = "done";

    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>"steam:400" or "gog:9".</summary>
    public required string Source { get; init; }

    public required string Title { get; init; }

    /// <summary>What the shop and Wikidata call it, to recognise it in the library.</summary>
    public List<string> Names { get; init; } = [];

    public List<int> Years { get; init; } = [];

    /// <summary>Its web page.</summary>
    public required string Address { get; init; }

    /// <summary>The picture as the shop names it, if known.</summary>
    public string? PictureAddress { get; set; }

    public string State { get; set; } = Open;

    /// <summary>Why it was declined.</summary>
    public string? Reason { get; set; }

    public DateTime CreatedAt { get; init; }

    /// <summary>In cents, 0 is free. Null if the shop names no price.</summary>
    public long? PriceCents { get; set; }

    public string? PriceCurrency { get; set; }

    /// <summary>When the shop last answered about the price, null if it never did.</summary>
    public DateTime? PriceCheckedAt { get; set; }

    /// <summary>The game that fulfilled it. No foreign key: the wish outlives it.</summary>
    public Guid? GameId { get; set; }

    /// <summary>A game that may be the wished one, for an admin to decide.</summary>
    public Guid? SuggestedGameId { get; set; }

    /// <summary>Games that an admin said are not the wished one.</summary>
    public List<Guid> NotGames { get; init; } = [];

    public List<WishUser> Users { get; init; } = [];
}

/// <summary>Somebody who wishes for a game.</summary>
public class WishUser
{
    public Guid WishId { get; init; }
    public Guid UserId { get; init; }
    public User User { get; init; } = null!;
    public DateTime JoinedAt { get; init; }

    /// <summary>A decision that the user has not seen yet.</summary>
    public bool HasNews { get; set; }
}

/// <summary>A folder of a PC that games can be installed into.</summary>
/// <param name="Free">Free bytes, null if the PC could not tell.</param>
public record DeviceFolder(string Path, long? Free, bool IsDefault);

/// <summary>
/// A PC with the client that takes installations from the web. It belongs to one session and goes with it, so
/// its owner is the user of that session.
/// </summary>
public class Device
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SessionId { get; init; }
    public Session Session { get; init; } = null!;
    public required string Name { get; set; }

    /// <summary>"windows", "linux" or "mac".</summary>
    public required string System { get; set; }

    public List<DeviceFolder> Folders { get; set; } = [];

    /// <summary>The games installed on it.</summary>
    public List<Guid> Games { get; set; } = [];

    /// <summary>Written only now and then, <see cref="Library.DeviceHub"/> knows better.</summary>
    public DateTime LastSeenAt { get; set; }

    public List<InstallOrder> Orders { get; init; } = [];
}

/// <summary>A game that a PC shall install. Its progress is only kept in <see cref="Library.DeviceHub"/>.</summary>
public class InstallOrder
{
    public const string Waiting = "waiting";
    public const string Loading = "loading";
    public const string Unpacking = "unpacking";
    public const string Failed = "failed";
    public const string Done = "done";

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid DeviceId { get; init; }
    public Device Device { get; init; } = null!;
    public Guid GameId { get; init; }
    public Game Game { get; init; } = null!;

    /// <summary>Null: the default folder of the PC.</summary>
    public string? Folder { get; init; }

    public string State { get; set; } = Waiting;
    public string? Error { get; set; }
    public DateTime CreatedAt { get; init; }

    /// <summary>When it was done or failed, null while it is active.</summary>
    public DateTime? FinishedAt { get; set; }
}
