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
- **Game files are never changed.** Neither are pictures of the user and NFO files of other programs.
- **Only what surely belongs to a game.** Each game is matched with an entry at Steam, GOG or Wikidata. Covers, details and texts follow it, and an admin can choose several entries, and from them the text and each picture. If the match is uncertain, an admin decides.

## Server

- `Library/LibraryScanner.cs` reads the folders, `GamePackages.cs` finds versions and updates.
- `Library/GameMatcher.cs` finds the entry of a game. `DetailsFetcher.cs` and `CoverFetcher.cs` load what belongs to it in the background, slowly enough for the limits of the shops.
- `Library/GameMedia.cs` and `GameNfo.cs` write into the games folders. Every change goes through them.
- `Library/WishList.cs` keeps the wishes of users and ticks them off when the game is there.
- `Library/AiWriter.cs` lets a language model write a description and compares it with the sources before it is saved.
- `Api/DeviceEndpoints.cs` and `Library/DeviceHub.cs` let users install on their own PCs. A PC belongs to one session and asks for its orders with long polling, so it needs no open port. An order is only a game and one of the folders that the PC has named.
- `Auth/SessionAuth.cs`: a random session token, as a cookie for the browser and in a header for the client. Only its hash is stored.

Archives are not opened on the server, except for a look into ZIP files to recognize games from GOG. Unpacked games are compressed with zstd while they are sent.

## Client

The pages come from `web/`. They reach the server only through the Rust part, which also keeps the session, so the pages never see it.

Archives are unpacked while they are downloaded and never stored. The client has its own LZMA2 decoder (`lzma.rs`), because it has to save its state every few seconds: this is how a download continues in the middle of a large 7z archive. Names of files from the server and from archives cannot lead out of the game's folder.

`orders.rs` carries out the orders from the web, if the user has allowed it. It can only begin an installation and cancel what an order has begun. `shell.rs` keeps the client running next to the clock.

## Roadmap

None of this exists yet:

1. Dependencies such as Visual C++ and DirectX
2. Run GOG installers, with scripts for install, start and uninstall
3. Older consoles in the browser, up to about PlayStation and Nintendo 64
4. Download purchases from a GOG account
5. Clients for Linux and macOS
