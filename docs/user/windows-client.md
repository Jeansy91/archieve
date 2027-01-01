# Windows client

The client shows the same library as the browser and can also install, start and remove games.

> [!NOTE]
> The client is an early version. Most tests so far ran on Linux, so please [report](https://github.com/Jeansy91/archieve/issues/new/choose) what does not work on your Windows computer.

![A game in the client, with the bar of installed games](../screenshots/client-game-light.webp)

## Install it

1. Download the file ending in `-setup.exe` from the [latest release](https://github.com/Jeansy91/archieve/releases/latest).
2. Start it. It is not signed, so Windows warns you: click **More info** and **Run anyway**.
3. Enter the address of your server, for example `nas:8080`, and sign in.

The release also has the SHA-256 checksum of the file. Builds of the current development state are on GitHub under **Actions**, **Client**, if you are signed in there.

## Install a game

Open its page and click **Installieren**. The first time you choose a folder for your games. Each game gets its own folder in it, named after its title. Folders that are already there are never touched.

If there are several versions, you can choose one. Games are installed one after another.

**Space:** 7z and ZIP archives are unpacked while they are downloaded, so you need only the space for the finished game. The client checks beforehand whether it is there.

**Memory:** large 7z archives can need up to 4 GB of free memory to unpack.

## Interrupted downloads

If the connection breaks or you close the client, click **Fortsetzen** (continue). It goes on close to where it stopped. **Verwerfen** (discard) deletes what is there so far.

## Play

**Spielen** starts the game. If it is not clear which file does that, the client asks once. You can change it later with **Startdatei ändern**.

The bar on the left shows all games on this computer. You can start them there even if the server cannot be reached.

## Remove a game

**Deinstallieren** deletes the whole folder of the game.

> [!WARNING]
> Save games that lie in this folder are deleted too. Copy them first if you want to keep them.

The client deletes only folders that it has created. It recognizes them by the file `.archieve.json`, so do not remove that.

## What it cannot do yet

- Update installed games. Remove the game and install it again.
- Run installers, for example those from GOG.
- Install what a game needs, such as Visual C++ or DirectX. If a game reports that something is missing, install it from Microsoft.

## If something does not work

**The server is not found.** Enter the address exactly as in the browser, with the port. **Anderer Server** on the sign-in page changes it.

**Not enough space.** The message says how much is missing. **Ordner ändern** on a game's page chooses another folder for the next games.

**A game does not start.** Choose another file with **Startdatei ändern**. Some games need software that is missing on your computer, see above.
