# Architecture

| Folder | Contents |
|---|---|
| `server/` | API in C# with ASP.NET Core and SQLite, also serves the web app |
| `web/` | Vue and TypeScript, the same pages for the browser and the client |
| `client/` | Desktop client with Tauri and Rust |
| `docs/` | These guides. The [website](https://jeansy91.github.io/archieve/) and the wiki are generated from them. |
| `website/`, `scripts/wiki-sync/` | The generators |

One Docker image contains the server, the built web app and the installer of the Windows client, which the web app offers for download. There are no other services.

## Principles

- **The folder is the truth.** What is known about a game lies next to it, in `game.nfo` and as pictures. The database is a cache for speed and can be built again from the folders. Only accounts, invitations and wishes exist nowhere else, which is why it is copied every day.
- **The library shows only what can be installed.** A game is in it once it is matched and has a confirmed start file for an offered version. Nothing else is stored as released, so this too is in `game.nfo`.
- **The contents of game files are never changed.** Files and folders are renamed, or complete versions replaced by updates, only when an admin clicks for it. The originals are then kept until an admin deletes them. Never touched are pictures of the user and NFO files of other programs.
- **Only what surely belongs to a game.** Each game is matched with an entry at Steam or GOG, or at IGDB if an admin has set it up. Wikidata helps to find games that are called differently there. Covers, details and texts follow it, and an admin can choose several entries, and from them the text and each picture. If the match is uncertain, an admin decides.

## Server

- `Library/LibraryScanner.cs` reads the folders, `GamePackages.cs` finds versions and updates.
- `Library/GameMatcher.cs` finds the entry of a game, and asks IGDB, if set up, only about uncertain ones. `DetailsFetcher.cs` and `CoverFetcher.cs` load what belongs to it in the background, slowly enough for the limits of the shops.
- `Library/GameMedia.cs` and `GameNfo.cs` write into the games folders. Every change goes through them.
- `Library/StartGuesser.cs` looks for the start file of games in the background, so that admins only have to confirm it. `Api/ManageEndpoints.cs` tells the Verwaltung what is still to do.
- `Library/WishList.cs` keeps the wishes of users and ticks them off when the game is in the library.
- `Library/AiWriter.cs` lets a language model write a description and compares it with the sources before it is saved.
- `Api/DeviceEndpoints.cs` and `Library/DeviceHub.cs` let users install on their own PCs. A PC belongs to one session and asks for its orders with long polling, so it needs no open port. An order is only a game and one of the folders that the PC has named.
- `Auth/SessionAuth.cs`: a random session token, as a cookie for the browser and in a header for the client. Only its hash is stored.

Archives are not unpacked on the server. It only reads their lists of files, to find start files and to recognize games from GOG in ZIP files. Unpacked games are compressed with zstd while they are sent.

## Client

The pages come from `web/`. They reach the server only through the Rust part, which also keeps the session, so the pages never see it.

Archives are unpacked while they are downloaded and never stored. The client has its own LZMA2 decoder (`lzma.rs`), because it has to save its state every few seconds: this is how a download continues in the middle of a large 7z archive. Names of files from the server and from archives cannot lead out of the game's folder.

`orders.rs` carries out the orders from the web, if the user has allowed it. It can only begin an installation and cancel what an order has begun. `shell.rs` keeps the client running next to the clock.

`shortcuts.rs` puts games on the desktop and into the start menu. A shortcut opens `archieve://start/<id>`, which the installer registers for the client (`plugins.deep-link` in `tauri.conf.json`, read by the bundler of Tauri). Any website can open such an address, so it names only an installed game: no path, no arguments. The window loads pictures from `archieve://` too, but that never leaves the client.

`renewal.rs` keeps the client itself up to date, from the installer in the server's image. All builds of `main` have the same version, so what counts is the build number, the number of commits. It is part of the comment that is signed together with the installer, so a server can neither offer a changed file nor an old one as new. The client has the public key (`client/update.pub`), the private one is only in the environment `client-signing` on GitHub.

## Roadmap

None of this exists yet:

1. Dependencies such as Visual C++ and DirectX
2. Run GOG installers, with scripts for install, start and uninstall
3. Older consoles in the browser, up to about PlayStation and Nintendo 64
4. Download purchases from a GOG account
5. Clients for Linux and macOS
