# Windows client

The client shows the same library as the browser and can also install, update, start and remove games.

> [!NOTE]
> The client is an early version. Most tests so far ran on Linux, so please [report](https://github.com/Jeansy91/archieve/issues/new/choose) what does not work on your Windows computer.

![A game in the client, with the bar of installed games](../screenshots/client-game-light.webp)

## Install it

1. Open your server in the browser, sign in and click **Client** at the top, then **Client für Windows herunterladen**. If the browser asks, keep the file.
2. Start it. It is not signed, so Windows warns you: click **More info** and **Run anyway**.
3. Enter the address of your server and sign in. The page with the download shows it to copy.

You get the client that belongs to the version of your server. If the server has none, for example because its image was built by hand, the button leads to the [latest release](https://github.com/Jeansy91/archieve/releases/latest) on GitHub: take the file ending in `-setup.exe`. The release also has its SHA-256 checksum.

Click your name at the top to sign out, or to change [your account](account.md) in the browser.

## Start, close and quit

- **Einstellungen** (settings) at the top of the client has the switch **Mit Windows starten** (start with Windows). Archieve then starts without a window and waits next to the clock.
- Closing the window does not quit Archieve. It stays next to the clock, and installations go on. Click the icon to open it again.
- To quit, right-click the icon and choose **Beenden**. On Windows 11 the icon may be behind the small arrow next to the clock.

## New versions of the client

The client keeps itself up to date. It regularly asks your server whether it has a newer client, downloads it in the background and installs it when that disturbs nobody:

- when you quit Archieve,
- at the next start, if it was not possible before,
- while Archieve [waits next to the clock](#start-close-and-quit) and no game or music is playing and nothing is being installed.

While the window is open, nothing restarts by itself. **Einstellungen** (settings) at the top of the client shows the version, and **Jetzt neu starten** installs a new one right away. Your games and settings stay.

The client always follows your server: when the server is updated, the clients come after it. It never goes back to an older version, not even if the server does. Every update is signed, and the client refuses files that are not from Archieve, even if they come from your server.

Version 0.1.0 cannot do this yet. Download the client from your server once more and install it over the old one. A client that you have built yourself does not update itself.

## Install a game

Open its page and click **Installieren**. A window opens that shows the version and the folder the game goes to, with its free space. If there are several versions or folders, you choose them there. **Installieren** in that window starts the download, **Abbrechen** closes it.

Below that, choose whether the game gets [shortcuts](#shortcuts).

The first time, the window shows your drives under **Installieren in**. Pick one: Archieve suggests a folder on it, and **Ändern** lets you take another one on the same drive. **Installieren** adds the drive and starts the download. Each game gets its own folder in it, named after its title. Folders that are already there are never touched.

Games are installed one after another.

You can also start it [from the browser or your phone](install-from-web.md).

Admins also see **Im Web bearbeiten** (edit in the browser) at the top right of a game's page. It opens the game in the **Verwaltung** (administration) in your browser. The first time you sign in there, then you get straight to the game.

**Space:** 7z and ZIP archives are unpacked while they are downloaded, so you need only the space for the finished game. The client checks beforehand whether it is there.

**Memory:** large 7z archives can need up to 4 GB of free memory to unpack.

## Install folders

**Einstellungen** (settings) at the top of the client shows your games folders under **Speicherplatz** (storage), one for each drive, with its free space. Click one to open it.

- You need at least one drive. **Laufwerk hinzufügen** adds another. As in Steam, it only offers drives that have no folder yet, so each drive has at most one.
- Archieve suggests a folder on the drive, **Ändern** lets you take another one there. If a disk is missing, plug it in and click **Neu suchen**. A network drive shows up once it is connected in Windows.
- New games go into the default folder, marked **Standard**. **Als Standard** makes another one the default.
- If you have several folders, you can choose one under **Installieren in** in the window for installing a game.
- **Ändern** picks another folder on the same drive in place of one, **Entfernen** takes it off the list. Neither moves or deletes files: games that are installed there stay in their folder and keep working.

**Ordner verwalten** in that window leads there too.

### What takes the space

An open folder has a bar that shows how much of the drive your games take (**Spiele**), how much everything else takes (**Anderes**) and how much is free (**Frei**). Below it are the games in the folder with their size and when you last played them, sorted by size, by **Zuletzt gespielt** (last played) or by name. The sizes of big games can take a moment.

To make room, tick games and click **Deinstallieren** below the list. They are removed one after the other, see [Remove a game](#remove-a-game). Games that are running or being installed, updated or moved cannot be ticked.

To move games to another drive, as in Steam, tick them and click **Verschieben** (move). Choose the folder they go to. A drive with too little space or one that cannot be reached cannot be chosen. With only one drive, **Laufwerk hinzufügen** adds another one first.

The games are moved one after the other, and you can go on using the client meanwhile. The list, the bar on the left and the page of a game show how far it is. While a game is being moved, you cannot play, update or uninstall it. One that is still waiting can be played. **Abbrechen** stops a move.

The original is only deleted once everything is copied. If something goes wrong, or the client or the computer stops in the middle, the game is still there in its old folder. The list then shows what happened: **Nochmal** (again) tries once more, **Verwerfen** (dismiss) removes the message.

Games that are still in a folder you have changed or removed are listed under that folder, marked **Nicht mehr in der Liste** (no longer in the list).

## Limit and pause downloads

**Downloads** in the **Einstellungen** (settings) at the top of the client controls how much of your connection Archieve takes:

- **Höchstgeschwindigkeit in MB/s** (maximum speed) counts for all downloads together: games, updates, new versions of the client and files that you save. An empty field means no limit. Internet connections are mostly sold in Mbit/s, 1 MB/s is 8 Mbit/s.
- **Keine Downloads, während Spiele laufen** (no downloads while games are running) is on from the start. When you start a game with Archieve, downloads pause and go on by themselves afterwards. This includes [installations from the web](install-from-web.md). Only files that you save yourself, such as a manual, are still downloaded.

The client does not notice games that you start without Archieve. A game that only starts a launcher which closes again right away also counts as ended after that.

## Interrupted downloads

If the connection breaks or you quit the client, click **Fortsetzen** (continue). It goes on close to where it stopped. **Verwerfen** (discard) deletes what is there so far.

## Play

**Spielen** starts the game. If it is not clear which file does that, the client asks once. You can change it later with the gear (**Startdatei und Verknüpfungen**).

If a game has more to start, such as an expansion or a map editor, the arrow next to **Spielen** (**Anderes starten**) shows it. Admins [set these entries](../admin/metadata.md#which-files-start-the-game) on the server. The client takes over changes when you open the game's page.

The bar on the left shows all games on this computer. You can start them there even if the server cannot be reached. Installed games also keep working if they are no longer in the library.

### Shortcuts

Under **Verknüpfungen** (shortcuts) in the window for installing, choose whether the game gets a shortcut on the desktop (**Auf dem Desktop**) and in the start menu (**Im Startmenü**), there in the folder `Archieve`. Archieve remembers your choice for the next game. To add or remove shortcuts later, click the gear on the game's page.

A shortcut starts the game without opening the window of Archieve. If Archieve is not running yet, it starts next to the clock. If the game cannot start, the window opens and says why.

You can rename shortcuts. They are deleted when you uninstall the game, except those that you have moved to another folder. Games installed [from the web](install-from-web.md) get none at first. If you uninstall Archieve itself, delete what is left of them by hand.

Shortcuts open an address such as `archieve://start/…`. It can only start a game that is installed already, with the start file that is set.

## Update a game

If the server has a newer version, the game's page and the bar say **Update verfügbar**. Click **Aktualisieren**. The newest version is the first offered one in the [order on the server](../admin/versions.md#order), even if an admin has set it.

The client takes the updates in between or the whole new version, whichever is the smaller download. It writes only the files that have changed, so it needs only the space for those. You can go on playing until the new files are put in place. If something goes wrong before that, the old version stays playable, and **Fortsetzen** goes on.

**Your own files** in the game's folder:

- Files you have added stay, for example save games.
- If you have changed a file and the update brings a new one, the new one counts. Yours moves to the folder `Gesicherte Dateien` in the game's folder, and the page tells you so.
- If you have changed a file that the update does not change, or only deletes, yours stays.

For games that were installed with version 0.1.0, the client does not know what you have changed. It then keeps every file that it replaces in `Gesicherte Dateien`, and deletes nothing. If everything works, you can delete that folder.

## Remove a game

The trash can (**Deinstallieren**) deletes the whole folder of the game.

You can also remove several games at once in the [settings](#what-takes-the-space).

> [!WARNING]
> Save games that lie in this folder are deleted too. Copy them first if you want to keep them.

The client deletes only folders that it has created. It recognizes them by the file `.archieve.json`, so do not remove that. The file `.archieve-files.json` next to it is needed for updates.

## What it cannot do yet

- Run installers, for example those from GOG. Games that only have one are not in the library yet.
- Install what a game needs, such as Visual C++ or DirectX. If a game reports that something is missing, install it from Microsoft.

## If something does not work

**The server is not found.** Enter the address exactly as in the browser, with the port. **Anderer Server** on the sign-in page changes it.

**Not enough space.** The message says how much is missing. Free some space and click **Fortsetzen**. Or click **Verwerfen**, [add a folder](#install-folders) on another drive, then click **Installieren** again and choose it under **Installieren in**. With **Als Standard** it gets the next games too.

**A game does not start.** Choose another file with the gear (**Startdatei und Verknüpfungen**). Some games need software that is missing on your computer, see above.
