# Admin guide

This guide is for the person who runs an Archieve server. It covers installing it, putting your games in, inviting others and keeping it healthy. How to use the library and the Windows client is in the [user guide](../user/index.md).

Archieve is a single Docker container with its own small database. Your games stay in your folders, and everything Archieve knows about a game is stored next to it.

> [!NOTE]
> The web app is in German only for now. This guide gives the German labels in bold and explains what they mean.

## Set up

1. [Installation](installation.md): Docker Compose, the games folder and the first start.
2. [Games folder](games-folder.md): how to name folders, more than one folder, write permission.
3. [Users and invitations](users.md): accounts for family and friends.
4. [Reverse proxy and HTTPS](reverse-proxy.md): for access from outside.

## Verwaltung

Everything admins do is in an area of its own: click **Verwaltung** (administration) in the top bar, on a phone under **Menü**. It is there in the browser only.

| | |
|---|---|
| **Übersicht** (overview) | what waits for you, and reading the folders |
| **Spiele** (games) | games that are **Nicht zugeordnet** (not matched), **Ohne Installation** (without installation) or **In der Bibliothek** (in the library), each with a page for its **Metadaten** and **Versionen** |
| **Wünsche** (wishes) | decide about [wishes](wishes.md) |
| **Nutzer** (users) | [accounts and invitations](users.md) |
| **KI** (AI) | [descriptions written by an AI](ai-texts.md) |

The library itself shows only [games that are ready to install](games-folder.md#from-folder-to-library).

## Your library

- [Versions and updates](versions.md): several versions of a game, updates, Linux and macOS.
- [Extras](extras.md): soundtracks, manuals, artbooks.
- [Covers, details and matching](metadata.md): where pictures and texts come from, and how to correct them.
- [Descriptions written by an AI](ai-texts.md): optional.
- [Wishes](wishes.md): games that your users miss.

## Run it

- [Configuration](configuration.md): all settings.
- [Backup and updates](backup-and-updates.md)
- [Privacy and security](privacy.md): what is stored and what leaves your server.
- [Troubleshooting](troubleshooting.md)

## What works today

| | |
|---|---|
| **Works** | Library in the browser, administration, accounts, covers and descriptions, extras with player and viewer, versions and updates on the server |
| **Early** | The Windows client: install, update, start and remove games. So far it has been tested mainly on Linux. |
| **Planned** | Running GOG installers, dependencies such as Visual C++ and DirectX, older consoles in the browser, connecting a GOG account. None of this exists yet. |
