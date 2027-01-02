# Covers, details and matching

Archieve looks up each game and loads a cover, banner, logo, screenshots, genre, developer and descriptions. It saves all of that in the game's folder.

## Matching

Archieve looks for the entry of each game at Steam and GOG. It also asks Wikidata, to find games that are called differently there. If you have set up [IGDB](#igdb), it helps with games that are still uncertain after that. Everything that comes from the internet follows this entry, unless an admin [chooses pictures by hand](#choosing-pictures-by-hand).

With a large library, the first matching can take an hour or more, because Steam and Wikidata limit the number of requests. It continues by itself in the background.

- **Certain:** the name and the year fit.
- **Uncertain:** everything else. Archieve shows its best guess for now.

Admins find uncertain games under **Verwaltung** > **Spiele** > **Nicht zugeordnet** (not matched). If the guess is right, **Stimmt** confirms it, otherwise **Auswählen** (choose) opens the matching page of that game. For any other game, open it in the **Verwaltung** and click **Ändern** (change) under **Zuordnung und Bilder** (matching and pictures) on its tab **Metadaten**. An uncertain game stays out of the library.

### Which entries are this game

Mark all entries that are right, also from several shops, up to five, for example the ones at Steam and at GOG. If yours is missing, search for another term or paste the address of a page at Steam or GOG. With [IGDB](#igdb) set up, its entries are offered for every game too, and addresses like `https://www.igdb.com/games/...` work. Title and folder of the game stay as they are.

- If you mark nothing, Archieve looks nothing up for this game. It counts as matched and can be released.
- **Automatisch suchen** (search automatically) gives a game you have decided on back to Archieve.

### What Archieve takes from them

- **Text:** every marked entry shows its whole text, you choose the one that leads. It also gives genre, developer and year, the others complement it.
- **Cover, banner, logo and gameplay pictures:** see [choosing pictures by hand](#choosing-pictures-by-hand). Without your choice, Archieve takes the best from the marked entries.

**Übernehmen** (apply) saves everything at once. Applying an uncertain match as it is confirms it.

Archieve never changes your choice by itself. If you remove an entry, it removes what it loaded from it. Your own texts and pictures stay.

![Games without a match, with their suggestions](../screenshots/matching-light.webp)

## Choosing pictures by hand

The same page lists what the marked entries and SteamGridDB have for each kind. Mix them as you like: one cover, banner and logo, and up to twelve gameplay pictures from different entries, in the order you want. The filter shows one source only, the magnifier shows a picture large. **Archieve wählen lassen** (let Archieve choose) leaves a kind to Archieve again.

- Your choice stays when the entries change, as long as the entry it comes from is still marked.
- It ends when you delete the chosen file from the folder.
- [Your own pictures](#your-own-pictures) stay. Where Archieve does not know whether a picture is yours, it asks before replacing it.

## Covers

Archieve takes the first one it finds:

1. the cover in the game's folder
2. SteamGridDB, if you have set a key
3. Steam or GOG, from the entries for the pictures
4. [IGDB](#igdb), if the game has an entry there
5. otherwise a drawing

Banner and logo follow the same order, but without GOG, which has none, and without a drawing. Gameplay pictures come from Steam, GOG or IGDB, because SteamGridDB has none. If SteamGridDB does not answer, Archieve takes the next source. Games from before this version get their cover, banner and logo exchanged once if a key is set, also if you set it later. This happens little by little in the background. Your own and chosen pictures stay, and so does every picture for which SteamGridDB has no replacement. Pictures from online that are over 10 MB are made smaller, at most 3840 pixels wide or high.

SteamGridDB has the largest choice, also for old games. The key is free: sign in at [steamgriddb.com](https://www.steamgriddb.com), create it in the preferences under **API** and put it into `.env`:

```sh
ARCHIEVE_STEAMGRIDDB_KEY=your-key
```

Then run `docker compose up -d`.

After you have added many games, covers appear little by little, because Steam allows only a few requests. Details take about one minute for ten games.

## IGDB

[IGDB](https://www.igdb.com) is an optional further source. Without it nothing changes. It is free for non-commercial use only, and you need a free application at Twitch:

1. Have a Twitch account with two-factor authentication.
2. Register an application at [dev.twitch.tv/console/apps](https://dev.twitch.tv/console/apps), with `https://localhost` as **OAuth Redirect URL** and **Confidential** as client type.
3. Copy the **Client-ID** and create a secret with **New Secret**.
4. Open **Verwaltung** > **Quellen** (sources) as an admin, enter both in the card **IGDB** and save. Archieve tests the access while saving.

- Right after that, all uncertain games are searched again. Later, Archieve asks IGDB by itself only for games that are still uncertain after Steam, GOG and Wikidata.
- IGDB also leads to the right Steam or GOG entry if a game is called differently there.
- Certain matches and entries you have chosen never change because of it.
- From its entries come an English text (no German one), genre, developer, year, cover, banner, logo and gameplay pictures. Archieve takes them by itself only from a game's IGDB entry.

The access is stored in `/data/igdb.json`, in plain text and readable only on the server. It is not in the database or its backups, and the app never shows it again. If Twitch rejects it later, IGDB is off and the page **Quellen** says so. [Wishes](wishes.md) do not use IGDB.

> [!NOTE]
> The connection to IGDB is tested with simulated answers so far. Please report it if it does not work.

## What lies in the folder

```
Kilometer Null [Gold Edition] (2021)/
  Screenshots/
    01.jpg
  banner.jpg
  cover.jpg
  game.nfo
  logo.png
  v2.7.7z
```

For a game that is a single archive, everything lies next to it: `Halbmast.nfo`, `Halbmast.jpg`, `Halbmast-banner.jpg`, `Halbmast-logo.png`, `Halbmast-screenshot-01.jpg`.

The folder comes before the database. You can change everything by hand and then read the folders in again.

### Your own pictures

Put a picture with the same name into the folder, as `.jpg`, `.png` or `.webp` up to 10 MB. `folder.jpg` counts as a cover too. In `Screenshots`, the first twelve by name are used. Archieve does not replace your pictures, unless you agree to it when you choose other entries.

### game.nfo

An XML file with title, edition, year, genre, developer and descriptions. Some elements you may want to change:

| Element | Meaning |
|---|---|
| `title`, `edition`, `year`, `genre`, `developer` | as shown on the page |
| `description`, `description_en` | German and English text in Markdown. If you change it, it counts as your own and is never overwritten. |
| `source` | the entry, for example `<source match="manual">steam:400</source>`, at IGDB `igdb:<number>`. There can be several: the first one leads and gives genre, developer and year, the others add texts. |
| `picturesource` | optional, entries for the pictures, for example `<picturesource>gog:9</picturesource>`, several are possible. Missing or empty: the pictures follow the texts. |
| `picked` | written by Archieve: kinds of pictures [chosen by hand](#choosing-pictures-by-hand), for example `<picked kind="cover">…</picked>` |
| `startfiles` | which files start the game, see below |
| `hiddenversions` | versions that [nobody is offered](versions.md#which-versions-are-offered) |
| `renamedversions` | former names of versions that Archieve [renamed](versions.md#correcting-names) |

An empty element means "there is none". If an element is missing, Archieve keeps what it knows. Elements of your own are kept. If there already is a `game.nfo` of another program, Archieve leaves it alone.

### Which files start the game

The client usually finds the file by its name, otherwise it asks once. Admins set it for everybody under **Startdateien** (start files), on the tab **Versionen** of the game in the **Verwaltung**. A game appears in the library only [once this is done](games-folder.md#from-folder-to-library). A game can have several of them, for example for an expansion or a map editor.

Each entry has a file and, if you like, a name and start parameters. Archieve suggests the programs it finds in the newest offered version. **Eintrag hinzufügen** adds one. **Speichern** saves, and for a game that is not in the library yet the button is **Freigeben** (release). The first entry is the default: **Spielen** starts it. The client offers the others in a menu next to it. Windows, Linux and Mac each have their own list.

In `game.nfo` it looks like this:

```xml
<startfiles>
  <windows>Bin/Game.exe</windows>
  <windows name="The Expansion" arguments="-window">Bin/Expansion.exe</windows>
  <windows name="Map editor">Tools/Editor.exe</windows>
</startfiles>
```

The path starts in the folder of the installed game. `linux` and `mac` work the same way.

## Descriptions

Archieve collects German and English texts from Steam and GOG, and English ones from [IGDB](#igdb), as far as they belong to the entries, and shows the first of them in tidy form. Every user chooses a [language](../user/account.md#language-of-the-descriptions).

With **Beschreibung bearbeiten** on the tab **Metadaten**, admins write their own text in Markdown. The one that was found is kept and can be brought back at any time. An [AI](ai-texts.md) can write uniform texts from the sources.

### Updating from a version with Wikipedia

Wikipedia is no longer a source. For games you already have:

- Entries of Wikipedia and Wikidata are removed. A game that has no entry left is searched again. If nothing certain is found, the game is missing from the library until you match it under **Nicht zugeordnet**, or confirm it there without an entry.
- Texts taken directly from Wikipedia disappear or are replaced by texts of the shops.
- Your own texts and texts by an AI stay. A text by an AI that used Wikipedia keeps its link to the article until it is written anew.

## Edition

The field **Edition** on the tab **Metadaten** sets, changes or removes the edition.
