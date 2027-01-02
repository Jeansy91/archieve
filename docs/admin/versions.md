# Versions and updates

A game's folder can hold several versions, each as 7z, as ZIP or unpacked in a subfolder. The name tells Archieve what it is:

| Name | Meaning |
|---|---|
| `v1.2.7z` | complete version 1.2 |
| `v1.1-to-v1.2.7z` | update with only the changes from 1.1 to 1.2 |
| `v1.2-linux.7z` | version for Linux |
| `v1.2-mac.7z` | version for macOS |

Without a system in the name it is for Windows. The same names work for `.zip` and for folders.

A name fits the [check](#rules-and-check) if its version has a digit and neither spaces nor `_`. A bare number should get a `v`: `v1.4.7z` instead of `1.4.7z`. Names like `b25839` or `update-7` are fine.

```
Nordlicht (2019)/
  v1.0.7z
  v1.0-to-v1.1.7z
  v1.1-to-v1.2.7z
  v1.2-linux.7z
```

Here, version 1.2 for Windows consists of the complete version 1.0 and two updates. The client downloads all three and applies them in order.

## What an update contains

An update holds whole files: everything that is new or has changed since the version before, in the same folders as in the game. Every update has to follow the one before without a gap, otherwise the client loads the complete version.

If the new version no longer has some files, put a text file named `.archieve-deleted.txt` at the top level of the update, with one file per line:

```
data/old-level.pak
bin/helper.dll
```

It is UTF-8 text with paths relative to the game's folder. Write files only: no folders, wildcards or comments. Empty folders disappear by themselves. If a line is invalid, the client does not apply the update. Complete versions need no such list.

## Order

Archieve sorts by number, so `v1.10` is newer than `v1.9`. If the numbers do not fit together, such as `b7` and `v2.1`, the version that the updates lead to is the newest, otherwise the one with the latest file date.

Admins can set the order themselves: under **Verwaltung**, open the game and its tab **Versionen**, then drag the versions or use the arrows. **Automatisch sortieren** (sort automatically) gives the order back to Archieve. Versions without a number cannot be moved.

## Which versions are offered

The same list has a box for each version and system. Untick a version and nobody is offered it any more. The newest one is then the first offered. A game without any offered version leaves the library.

The files stay. Archieve notes the choice in the game's `game.nfo`:

```xml
<hiddenversions>
  <version system="windows">v1.3</version>
</hiddenversions>
```

![Versions of a game in the Verwaltung](../screenshots/edit-versions-light.webp)

## Rules and check

Under **Verwaltung** > **Spieldateien** (game files) you set how versions should be stored, and see what deviates. Nothing happens without your click. Archieve then [renames](#correcting-names), [turns complete versions into updates](#turning-complete-versions-into-updates) or [changes the format](#changing-the-format). When it converts, it keeps the originals.

The rules, under **Regeln**:

| Rule | Choices | At first |
|---|---|---|
| **Versionen liegen als** (versions are stored as) | 7z, ZIP, **Entpackt** (unpacked) or **Egal** (any) | any |
| **Updates immer inkrementell** (updates always incremental) | yes or no. If yes, the oldest version stays complete and each newer one should be an update. | no |
| **Nur wenn es mindestens spart** (only if it saves at least) | 10, 30 or 50 %. Below that, a complete version is no deviation. | 30 % |
| **Namen der Spieleordner** (names of the game folders) | `Titel [Edition] (Jahr)`, `Titel (Jahr)`, `Titel`, a pattern of your own or **Egal** (not checked) | `Titel [Edition] (Jahr)` |

A pattern of your own uses the placeholders `{Titel}` (title), `{Edition}` and `{Jahr}` (year). `{Titel}` has to appear once, the others at most once. Edition and year are left out, with their brackets, if a game has none. Characters that Windows does not allow are replaced: “Halde 9: Nachtschicht” becomes `Halde 9 - Nachtschicht`. The pattern may have up to 100 characters, none of `/ \ : * ? " < > |`, and must not start with `.` or `_` or end with `.` or a space.

**Prüfung** shows what deviates: game folders that do not match the pattern, names of versions that do not fit (see above), complete versions that could be updates, and versions in another format. Archieve checks after reading in the folders, after you change the rules and when you click **Neu prüfen** (check again). As long as the names of a game's versions do not fit, it does not look for possible updates there, because their order is not certain.

**Nur zur Info** (just so you know) lists what is no deviation, for example an update whose starting version is missing, or a version that an update would hardly make smaller.

### Correcting names

**Umbenennen** gives a game folder, or all versions of a game that do not fit, the name shown next to it. **Alle … umbenennen** does that for all games. As long as you stay on the page, **Rückgängig** (undo) brings the old names back.

- Nothing is overwritten. If the new name already exists, or Archieve cannot read a version from the old one, there is no button: rename it yourself.
- Your order of the versions and the hidden ones stay. Archieve notes the old names of versions in the `game.nfo`, so that installed games are not offered the same version as an update. For that, the client has to be as new as the server.
- Downloads of these versions that are running start over.
- To rename game folders, user 1654 must be able to write in the games folder itself, see [write permission](games-folder.md#write-permission).

### Turning complete versions into updates

If you have set **Updates immer inkrementell**, **Umwandeln** (convert) builds an update with only the changes from a complete version, for example `v1.1-to-v1.2.7z` from `v1.2.7z`. This works for 7z, ZIP and unpacked versions. The update gets the format of your rules right away.

The work runs in the background, one version after the other, and can take hours for large games. You can close the page. After a restart of the server, a job starts from the beginning. Under **Aufträge** (jobs) you see the progress and can cancel.

1. Archieve compares the contents of all files, packs the changed ones and lists the deleted ones.
2. It reads the new update back. Together with the version before, it must give exactly the files of the complete version. If not, or if it saves less than your rule asks for, everything stays as it was.
3. If somebody is downloading the version, it waits. Then the update takes its place, and the original moves to `.archieve/originals` in the folder of the game.

**Originale** (originals) lists what was kept. **Zurückholen** (bring back) restores the complete version and removes the update. **Löschen** (delete) is final, and only then do you gain the space.

Until then the update needs space in addition, and while it is being built, space for the changed files unpacked and packed. Archieve checks that first.

### Changing the format

If a version or an update is in another format than **Versionen liegen als** says, **Umwandeln** packs it again or unpacks it, for example `v1.2.zip` to `v1.2.7z`. It works the same way: in the background, with a check that every file stayed the same, and the original is kept under **Originale**. For clients it is the same version, so installed games are not offered an update.

- If the name does not fit the scheme, rename the version first.
- If the game lies directly in its folder, first move the files into a subfolder such as `v1.0` yourself.
- Archives with empty folders are not unpacked, because those folders would be missing after installing.
- To go from one archive to another, Archieve needs space for the unpacked game and the new archive.

### Settings for 7z

Under **Regeln** > **7z packen** you set what you know from 7-Zip: level, dictionary, word size, solid blocks and threads. The method is LZMA2.

A large dictionary makes archives smaller but needs memory: for packing about ten times the dictionary, from 4 threads on a multiple of that. Each PC needs up to the size of the dictionary for unpacking. 7-Zip lowers the dictionary to the size of the content, so small updates need less. The page shows both numbers, and Archieve does not start if the memory of the server or container is not enough. To convert existing archives, the server also needs as much memory as their dictionary is large.

Sizes marked **etwa** (about) are estimates. Archieve reads them from the lists of files in the archives, without unpacking them.

## What does not belong to the game

Subfolders such as `Installer` or `Nordlicht - Soundtrack` are left out. Put soundtracks and manuals into [`Extras`](extras.md), then they can be opened in Archieve.

> [!NOTE]
> The client installs the version you choose, and [updates installed games](../user/windows-client.md#update-a-game) to the newest one when the user wants to.
