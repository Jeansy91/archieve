# Covers, details and matching

Archieve looks up each game and loads a cover, banner, logo, screenshots, genre, developer and descriptions. It saves all of that in the game's folder.

## Matching

Archieve looks for the entry of each game at Steam and GOG and, if no shop has it, at Wikidata. Everything that comes from the internet follows this entry, unless an admin [chooses texts and pictures separately](#texts-and-pictures-separately).

With a large library, the first matching can take an hour or more, because Steam and Wikidata limit the number of requests. It continues by itself in the background.

- **Certain:** the name and the year fit.
- **Uncertain:** everything else. Archieve shows its best guess for now.

Admins find uncertain games under **Zuordnung** (matching) in the top bar. On the page of any game, **Zuordnung ändern** does the same. You can choose:

- one of the suggestions
- a result of the search (you can change the search term there; title and folder of the game stay as they are)
- the address of a page at Steam, GOG, Wikipedia or Wikidata
- **kein Eintrag** (no entry): Archieve then looks nothing up for this game

Each suggestion shows what it would bring: the beginning of the text, and with **Vorschau** (preview) the whole text and the pictures. For assigned and fitting entries this loads by itself, for the others when you press **Vorschau**.

Archieve never changes your choice by itself. If you choose another entry, it removes what it loaded for the old one. Your own texts and pictures stay.

### Texts and pictures separately

**Wählen** takes one entry for everything. With **Texte und Bilder getrennt wählen** you decide which entries the **Texte** (texts) and which the **Bilder** (pictures) come from, then **Übernehmen** (apply).

- Each can use up to five entries, which complement each other, for example texts from Steam and GOG, pictures from GOG.
- The entry you chose first goes before the others. For the texts it also gives genre, developer and year.
- Wikipedia has texts only.
- If you choose no entry for the pictures, they follow the texts.

Changing only the pictures leaves the texts alone, also a text written by an AI. Changing only the texts leaves the pictures alone, unless they follow the texts.

![Uncertain games with their suggestions](../screenshots/matching-light.webp)

## Choosing pictures by hand

**Bilder auswählen** (choose pictures) on the game's page shows what is there for the cover, banner, logo and the gameplay pictures, from all entries of the game and from SteamGridDB. You choose one cover, banner and logo, and up to twelve gameplay pictures in the order you pick them. **Automatisch** (automatic) leaves the choice to Archieve again.

- Your choice stays when the entries for the pictures change.
- It ends when you choose another entry for everything, or when you delete the chosen file from the folder.
- [Your own pictures](#your-own-pictures) stay. Where Archieve does not know whether a picture is yours, it asks before replacing it.

## Covers

Archieve takes the first one it finds:

1. the cover in the game's folder
2. SteamGridDB, if you have set a key
3. Steam or GOG, from the entries for the pictures
4. otherwise a drawing

SteamGridDB has the largest choice, also for old games. The key is free: sign in at [steamgriddb.com](https://www.steamgriddb.com), create it in the preferences under **API** and put it into `.env`:

```sh
ARCHIEVE_STEAMGRIDDB_KEY=your-key
```

Then run `docker compose up -d`.

After you have added many games, covers appear little by little, because Steam allows only a few requests. Details take about one minute for ten games.

## What lies in the folder

```
Kilometer Null [Gold Edition] (2021)/
  v2.7.7z
  game.nfo
  cover.jpg
  banner.jpg
  logo.png
  Screenshots/
    01.jpg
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
| `source` | the entry, for example `<source match="manual">steam:400</source>`. There can be several: the first one leads and gives genre, developer and year, the others add texts. |
| `picturesource` | optional, entries for the pictures, for example `<picturesource>gog:9</picturesource>`, several are possible. Missing or empty: the pictures follow the texts. |
| `picked` | written by Archieve: kinds of pictures [chosen by hand](#choosing-pictures-by-hand), for example `<picked kind="cover">…</picked>` |
| `startfiles` | which files start the game, see below |

An empty element means "there is none". If an element is missing, Archieve keeps what it knows. Elements of your own are kept. If there already is a `game.nfo` of another program, Archieve leaves it alone.

### Which files start the game

The client usually finds the file by its name, otherwise it asks once. With **Startdateien** on the game's page, admins set it for everybody. A game can have several of them, for example for an expansion or a map editor.

Each entry has a file and, if you like, a name and start parameters. Archieve suggests the programs it finds in the newest version. The first entry is the default: **Spielen** starts it. The client offers the others in a menu next to it. Windows, Linux and Mac each have their own list.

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

Archieve collects German and English texts from Steam, GOG and Wikipedia, as far as they belong to the entries, and shows the first of them in tidy form. Every user chooses a [language](../user/account.md#language-of-the-descriptions).

With **Beschreibung bearbeiten**, admins write their own text in Markdown. The one that was found is kept and can be brought back at any time. An [AI](ai-texts.md) can write uniform texts from the sources.

## Edition

**Edition angeben** on the game's page sets, changes or removes the edition.
