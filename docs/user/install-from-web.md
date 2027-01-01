# Install from the web

Start installing a game on your PC from any browser, for example from your phone. The [Windows client](windows-client.md) on that PC does the work.

## Connect a PC

1. [Install the client](windows-client.md#install-it) on the PC and sign in with your account.
2. Choose at least one [install folder](windows-client.md#install-folders).
3. Open **Einstellungen** (settings) at the top of the client and switch on **Installationen aus dem Web erlauben**.

The switch also turns on **Mit Windows starten** (start with Windows), so that installations arrive after a restart too. That is [a setting of its own](windows-client.md#start-close-and-quit): it stays on when you switch the installations off. You can turn it off, then installations wait until you open Archieve.

If you switch the installations off, the PC disappears from the web.

The switch counts for this one PC and this one server.

## Install a game

Open the page of the game in the browser and click **Installieren**. Choose the PC and, if it has several folders, where the game goes. Archieve always takes the newest version for the system of the PC.

**If the PC is off,** the installation waits and starts the next time it is on. Archieve cannot wake a PC up.

**Installationen** at the top shows all installations with their progress. You can cancel them there, or try again what has failed. Cancelling deletes what was loaded so far, never a game that is already installed.

Windows does not go to sleep while a game is being installed.

## Your PCs

**Meine PCs**, below the list of installations and in your account, shows the connected PCs, up to 20. **Entfernen** signs the client on that PC out. The installed games stay there.

Changing your password signs out your PCs too. Sign in there again to connect them.

## Who can do this

- Only you see your PCs and install on them, not even admins can.
- From the web, games can only be installed. Nothing can be started, updated or removed.
- A game only goes into a folder that you have chosen on that PC.
- The server knows the name of the PC, its install folders with their free space, and which games are installed. Whoever runs the server could read that in its database.

> [!WARNING]
> If your server is reachable from the internet, use HTTPS. Without it, somebody on the way could pretend to be your server and have your PC load files.
