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

## Order

Archieve sorts by number, so `v1.10` is newer than `v1.9`. If the numbers do not fit together, such as `b7` and `v2.1`, the version that the updates lead to is the newest, otherwise the one with the latest file date.

Admins can set the order themselves on the game's page with **Versionen sortieren**.

## What does not belong to the game

Subfolders such as `Installer` or `Nordlicht - Soundtrack` are left out. Put soundtracks and manuals into [`Extras`](extras.md), then they can be opened in Archieve.

> [!NOTE]
> The client installs the version you choose. Updating a game that is already installed is planned. Until then, remove it and install it again. Mind save games that lie in the game's folder.
