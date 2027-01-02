# Games folder

Every subfolder is one game. A single ZIP or 7z file is a game too.

```
games/
  Kilometer Null [Gold Edition] (2021)/
    data/
    Kilometer.exe
  Nordlicht (2019)/
    v1.2.7z
  Halbmast (2017).zip
```

After you have added or changed something, click **Ordner einlesen** under **Verwaltung** > **Übersicht**. Archieve does not look by itself.

## Names

The best pattern is `Title [Edition] (Year)`. Edition and year are optional, but the year helps a lot to find the right cover and description, for example when there is an original and a remake.

| Folder | Becomes |
|---|---|
| `Nordlicht (2019)` | title "Nordlicht", year 2019 |
| `Kilometer Null [Gold Edition] (2021)` | with the edition "Gold Edition" |
| `Kilometer_Null` | title "Kilometer Null" |

If you rename a folder, Archieve recognizes the game again. If a folder is gone, the game disappears from the library and comes back when the folder does.

Folders whose name starts with `_` or `.` are skipped.

**Verwaltung** > **Spieldateien** shows which folders [do not match the pattern you want](versions.md#rules-and-check).

## What counts as a game

- **Archives:** `.7z` and `.zip`. RAR and split archives (`.7z.001`) are not recognized.
- **Unpacked:** the files of a portable game, directly in the game's folder or in a [version folder](versions.md).
- **Installers and disc images:** Archieve lists the game in the **Verwaltung**, but not in the library.

Games from GOG are recognized by their files, wherever they are. Only 7z archives are not searched for that.

## From folder to library

The library shows only games that are

1. **matched**: Archieve is [certain](metadata.md#matching) which game it is, or an admin has decided, also that there is no entry for it, and
2. **installable**: there is a version as 7z, ZIP or unpacked, and an admin has confirmed the file that starts it.

Everything else waits under **Verwaltung** > **Spiele**, where only admins see it:

- **Nicht zugeordnet** (not matched): if the guess is right, click **Stimmt**, otherwise **Auswählen** (choose).
- **Ohne Installation** (without installation): Archieve looks into the games for the start file. Where exactly one fits, check the list and click **Alle N freigeben** (release all N). Otherwise choose the file and click **Freigeben** (release). **Rückgängig** takes it back, **Öffnen** leads to [versions and start files](metadata.md#which-files-start-the-game).

![Games waiting for their release, with the start files that were found](../screenshots/install-light.webp)

Games with only an installer from GOG wait there too, because the client cannot run those yet. There is nothing to do for them: they appear by themselves once it can. Disc images and other installers are not supported. Add a 7z or ZIP file or an unpacked folder to such a game.

Releasing is nothing but saving the start file, so it is kept in the game's `game.nfo`. A game leaves the library again if you remove its start files or offer [none of its versions](versions.md#which-versions-are-offered). Installed games keep working in the client.

## More folders

You can use any number of folders. Create `compose.override.yaml` next to `compose.yaml`, with one line per folder:

```yaml
services:
  archieve:
    volumes:
      - /mnt/user/games-gog:/more-games/gog
      - /mnt/user/games-old:/more-games/old
```

On the left is the path on your server, after `/more-games/` a name of your choice. Do not change that name later, otherwise Archieve takes the games in it for new ones. Run `docker compose up -d` and read the folders in. If you remove a line, its games disappear the next time you do that.

## Write permission

Archieve never changes the contents of your game files, and renames or replaces them only when an admin [clicks for it](versions.md#rules-and-check). It adds pictures and a file named `game.nfo`, see [covers, details and matching](metadata.md#what-lies-in-the-folder). For that, user 1654 must be able to write.

- **A folder only for Archieve:** `sudo chown -R 1654:1654 /path/to/games`, again after you have added games
- **A folder that others use too** keeps its owner if you give user 1654 access in addition:

  ```sh
  sudo setfacl -R -m u:1654:rwX,d:u:1654:rwX /path/to/games
  ```

  The command is in the package `acl`, and the file system must support ACLs. Folders that you move instead of copy keep their old permissions, so run it again after that. On a NAS, the same is often possible in its web interface.

If Archieve cannot write, everything else still works. After reading the folders it tells you how many are affected.
