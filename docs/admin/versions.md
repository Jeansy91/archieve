# Versions and updates

A game's folder can hold several versions, each as 7z, as ZIP or unpacked in a subfolder. The name tells Archieve what it is:

| Name | Meaning |
|---|---|
| `v1.2.7z` | complete version 1.2 |
| `v1.1-to-v1.2.7z` | update with only the changes from 1.1 to 1.2 |
| `v1.2-linux.7z` | version for Linux |
| `v1.2-mac.7z` | version for macOS |

Without a system in the name it is for Windows. The same names work for `.zip` and for folders.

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

## What does not belong to the game

Subfolders such as `Installer` or `Nordlicht - Soundtrack` are left out. Put soundtracks and manuals into [`Extras`](extras.md), then they can be opened in Archieve.

> [!NOTE]
> The client installs the version you choose, and [updates installed games](../user/windows-client.md#update-a-game) to the newest one when the user wants to.
