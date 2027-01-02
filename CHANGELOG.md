# Changelog

All notable changes are listed here. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions follow [Semantic Versioning](https://semver.org). Below 1.0, a new minor version may contain breaking changes.

## [Unreleased]

**After the update the library is empty or shorter** until an admin releases the games: **Verwaltung** > **Spiele** > **Ohne Installation** > **Alle N freigeben**. Games with a start file set before stay visible. [Why](docs/admin/backup-and-updates.md#the-library-is-shorter-after-updating-from-010)

### Server

- With a [SteamGridDB key](docs/admin/metadata.md#covers), banners and logos come from SteamGridDB first too, not only covers. Games you already have get these pictures exchanged once, little by little. Your own and chosen pictures stay. Pictures over 10 MB are passed over for the next one in the list.
- Sign in with a [passkey](docs/user/account.md#passkeys) instead of password and code, in the browser. This needs HTTPS and an address with a name.
- Everybody can protect their account with a [two-factor sign-in](docs/user/account.md#two-factor-sign-in): a code from an authenticator app in addition to the password, with recovery codes. Admins can [reset it for others](docs/admin/users.md#lost-phone), and a command on the server helps the only admin.
- **Verwaltung** > **Spieldateien**: set [rules for how versions are stored](docs/admin/versions.md#rules-and-check) and see what deviates. Names of game folders and versions that do not fit can be [corrected with a click](docs/admin/versions.md#correcting-names), one by one or all at once. Complete versions can be [turned into updates](docs/admin/versions.md#turning-complete-versions-into-updates) in the background, and versions can be [stored in another format](docs/admin/versions.md#changing-the-format) (7z, ZIP or unpacked), with settings for 7z as in 7-Zip. The originals are kept until you delete them.
- Wikipedia is no longer a source. Wikidata is still asked, to find games that are called differently at Steam or GOG. For existing games, entries of Wikipedia and Wikidata are removed, and a game with no entry left is searched again. If nothing certain is found, it is missing from the library until an admin matches it. Texts taken directly from Wikipedia disappear or are replaced by texts of the shops. Your own texts and texts by an AI stay, the latter with their link to Wikipedia until they are written anew.
- On a game's page and in the administration, the platforms of a game are shown as icons of Steam, GOG and IGDB instead of their names. Each icon leads to the entry.
- Signing out asks for confirmation first
- **Meine PCs** has a link back to where you came from
- Admins can add [IGDB as a further source](docs/admin/metadata.md#igdb) under **Verwaltung** > **Quellen**. It helps with uncertain games and brings English texts and pictures.
- In windows over the page, the buttons sit at the bottom right with the main one last, and actions inside the content are underlined words
- The library shows only [games that are ready to install](docs/admin/games-folder.md#from-folder-to-library): matched, with a 7z, ZIP or unpacked version whose start file an admin has confirmed. Games with only an installer from GOG wait until the client can run it.
- Everything admins do is in an area of its own, **Verwaltung**: an overview of what is to do, games, wishes, users and AI. The library and the pages of games have no buttons for editing any more, only one link for admins.
- Admins release games one by one or all with a clear start file at once, and can [hide versions](docs/admin/versions.md#which-versions-are-offered). The order of versions is changed by dragging or with arrows.
- A wish is ticked off once the game is in the library, not already when its files are there
- The large view of gameplay pictures shows all of them as small pictures below, to jump to one
- Signing in leads to the page you wanted to open, not always to the library
- Creating the first account needs a [token from the server's log](docs/admin/installation.md#start), so that nobody else can take over a new server
- The log no longer lists every request and database command, so that messages are easy to find
- On phones and other narrow screens the top bar stays in one row, with the links under **Menü**
- The top bar stays visible while scrolling
- On a game's page a slim banner with its name stays visible while scrolling
- Empty pages, loading, errors and confirmations look alike everywhere, with an icon on a plane of its own. Empty pages say what to do next.
- The library and the search results show covers upright and as a whole
- The genres stay on one line that scrolls sideways
- The logo on the pages for setup and sign-in is no longer cut off in large windows
- Games can have [several start files](docs/admin/metadata.md#which-files-start-the-game) with names and start parameters, for example for an expansion or a map editor. Admins edit them in the **Verwaltung**.
- Everyone signed in can [download the Windows client](docs/user/windows-client.md#install-it) from the server, in the version that belongs to it. The image brings the installer along.
- Users can [wish for games](docs/user/wishes.md) that are missing and join the wishes of others. Admins [accept or decline](docs/admin/wishes.md) them, with price and link to Steam or GOG. Archieve ticks a wish off once the game is in a games folder.
- Admins [match a game on a page of its own](docs/admin/metadata.md#matching): they mark all entries that are right, also from several shops, and choose the text among them. The list of uncertain games names the folder of each.
- On the same page, admins can [choose cover, banner, logo and gameplay pictures by hand](docs/admin/metadata.md#choosing-pictures-by-hand), mixed from all marked entries and in their own order
- Users can [install games on their own PCs from the browser](docs/user/install-from-web.md), also from the phone, and watch the progress. If the PC is off, the installation waits.
- Long descriptions are folded on phones, **Mehr ansehen** shows the rest. The lines about the sources are gone, texts based on Wikipedia keep a small link to the article.
- The button for a [new text by the AI](docs/admin/ai-texts.md) shows that it is being written. The finished text appears by itself, and a failure is shown with its reason.
- [Texts by the AI](docs/admin/ai-texts.md) follow a fixed order of sections and avoid praise and stock phrases. Texts already written stay until they are written anew.

### Windows client

- [Updates itself](docs/user/windows-client.md#new-versions-of-the-client) from your server, in the background and only when nothing is running. **Version 0.1.0 cannot do that yet: download the client once more** and install it over the old one.
- Can [start with Windows](docs/user/windows-client.md#start-close-and-quit). Closing the window leaves it next to the clock, and only **Beenden** there quits it.
- Puts [shortcuts](docs/user/windows-client.md#shortcuts) to games on the desktop and into the start menu, when installing or later with the gear. They start the game even if Archieve is not running yet.
- Can [limit the speed of downloads](docs/user/windows-client.md#limit-and-pause-downloads), and pauses them while a game is running. Both are in the settings.
- A settings page manages the [install folders](docs/user/windows-client.md#install-folders): add drives as in Steam, one folder each, with a default, and a window for installing a game lets you choose version and folder
- **Speicherplatz** in the settings shows [what takes the space](docs/user/windows-client.md#what-takes-the-space) on each drive, with the size of every game, and uninstalls several at once or moves them to another drive
- Takes [installations from the web](docs/user/install-from-web.md) if you allow it in the settings. It then starts with Windows and waits next to the clock.
- Admins get from a game's page to its administration in the browser with [**Im Web bearbeiten**](docs/user/windows-client.md#install-a-game)
- Click your name for your account settings and for signing out. The settings have the language of the descriptions, the password is changed in the browser. ([Your account](docs/user/account.md))
- Starts the default with **Spielen** and offers the other start files of a game in a menu next to it
- Updates installed games, with small updates or the complete version, and loads and writes only what is needed
- Keeps files that you have added or changed when updating
- The pictures of the installed games are no longer cut off at their leaning edges
- Updates can [list files to delete](docs/admin/versions.md#what-an-update-contains), also when a game is installed from several packages

### Fixed

- The field for a start file suggests the programs of the game while typing, and all drop-downs are Archieve's own
- Logo no longer shows a small notch above the tip of the star.
- The list of AI models also opens when a model is already entered, for example on Android phones
- Matching no longer gets stuck because Wikidata refuses too many requests. Archieve asks more slowly and waits as long as Wikidata says.
- A title that the search of GOG cannot handle no longer holds up the other games
- Titles with a dash, such as "Name - Subtitle", are found at Steam, and unrelated games from GOG no longer show up when matching
- All gameplay pictures are loaded in full size, not only the first. Small ones already there are replaced, your own and chosen pictures stay.
- The large view of gameplay pictures no longer enlarges small ones, which only made them blurry

## [0.1.0] - 2027-01-01

The first public version.

### Server

- Reads any number of games folders with games as 7z, ZIP or unpacked, and takes title, edition and year from the name
- Recognizes versions, updates and systems by their names, and games from GOG by their files
- Matches each game with an entry at Steam, GOG or Wikidata and loads cover, pictures, details and texts for it
- Saves everything about a game in its folder, with a readable `game.nfo`
- Descriptions in German and English, optionally written by an AI and compared with the sources
- Extras such as soundtracks, manuals and artbooks with player and viewers
- Accounts by invitation link, admin rights, a daily copy of the database that is restored by itself

### Windows client (early version)

- Shows the library and installs, starts and removes games
- Unpacks 7z and ZIP while downloading, and continues interrupted downloads
- Lists installed games in a bar that also works without the server
- Tested mainly on Linux so far. The installer is not signed.

[Unreleased]: https://github.com/Jeansy91/archieve/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/Jeansy91/archieve/releases/tag/v0.1.0
