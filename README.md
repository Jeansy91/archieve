<p align="center">
  <br>
  <picture><source media="(prefers-color-scheme: dark)" srcset="docs/badges/wordmark-dark.svg"><img src="docs/badges/wordmark.svg" height="80" alt="Archieve"></picture>
  <br><br>
</p>

<h3 align="center">A game library for your own collection, with a client that installs and starts the games.</h3>

<p align="center">
  Self-hosted, for you, your family and friends.<br>
  Archieve reads your games folders, gives every game a page with pictures and a description<br>
  and keeps all of it next to your games instead of in a database only it can read.
</p>

<p align="center">
  <a href="#quick-start"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/badges/docker-dark.svg"><img src="docs/badges/docker.svg" height="56" alt="Run with Docker"></picture></a>
  &nbsp;
  <a href="https://jeansy91.github.io/archieve/user/"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/badges/manual-dark.svg"><img src="docs/badges/manual.svg" height="56" alt="Read the manual"></picture></a>
</p>

<p align="center">
  <a href="https://jeansy91.github.io/archieve/">Website</a> &middot;
  <a href="https://jeansy91.github.io/archieve/admin/">Admin guide</a> &middot;
  <a href="https://jeansy91.github.io/archieve/user/">User guide</a> &middot;
  <a href="https://jeansy91.github.io/archieve/de/">Deutsch</a> &middot;
  <a href="https://github.com/Jeansy91/archieve/wiki">Wiki</a> &middot;
  <a href="CHANGELOG.md">Changelog</a> &middot;
  <a href="https://github.com/Jeansy91/archieve/issues/new/choose">Report a bug</a>
</p>

<p align="center">
  <a href="https://github.com/Jeansy91/archieve/releases/latest"><img src="https://img.shields.io/github/v/release/Jeansy91/archieve?sort=semver&style=flat" alt="Latest release"></a>
  <a href="https://github.com/Jeansy91/archieve/actions/workflows/ci.yml"><img src="https://img.shields.io/github/actions/workflow/status/Jeansy91/archieve/ci.yml?branch=main&label=CI&style=flat" alt="CI"></a>
  <a href="LICENSE"><img src="https://img.shields.io/github/license/Jeansy91/archieve?style=flat" alt="License: AGPL-3.0"></a>
</p>

<p align="center">
  <picture><source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/library-dark.webp"><img src="docs/screenshots/library-light.webp" width="900" alt="The library: games with their covers, sorted by letter"></picture>
</p>

> [!NOTE]
> Archieve is below version 1.0. The server is usable, the Windows client is an early version that has been tested mainly on Linux so far. The web app is in German only for now. Read the [changelog](CHANGELOG.md) before you move to a new minor version.

*Archieve*: archive, and achieve.

## Features

<table>
<tr>
<td align="center" valign="top" width="50%">
<br>
<img src="docs/badges/feature-folders.svg" width="48" height="48" alt="">
<br><br>
<b>Your folders stay the truth</b>
<br><br>
Covers, texts and a readable <code>game.nfo</code> lie next to each game. Game files are never changed.
<br><br>
<a href="docs/admin/games-folder.md">Games folder</a>
<br><br>
</td>
<td align="center" valign="top" width="50%">
<br>
<img src="docs/badges/feature-pages.svg" width="48" height="48" alt="">
<br><br>
<b>A page for every game</b>
<br><br>
Pictures and descriptions from Steam, GOG and Wikipedia, in German or English, and from IGDB if you set it up. You correct what does not fit.
<br><br>
<a href="docs/admin/metadata.md">Covers, details and matching</a>
<br><br>
</td>
</tr>
<tr>
<td align="center" valign="top" width="50%">
<br>
<img src="docs/badges/feature-client.svg" width="48" height="48" alt="">
<br><br>
<b>Install and play</b>
<br><br>
The Windows client unpacks while it downloads, continues after interruptions and starts your games.
<br><br>
<a href="docs/user/windows-client.md">Windows client</a>
<br><br>
</td>
<td align="center" valign="top" width="50%">
<br>
<img src="docs/badges/feature-versions.svg" width="48" height="48" alt="">
<br><br>
<b>Versions and updates</b>
<br><br>
Several versions side by side, with small updates on top, for Windows, Linux and macOS.
<br><br>
<a href="docs/admin/versions.md">Versions and updates</a>
<br><br>
</td>
</tr>
<tr>
<td align="center" valign="top" width="50%">
<br>
<img src="docs/badges/feature-extras.svg" width="48" height="48" alt="">
<br><br>
<b>Soundtracks and manuals</b>
<br><br>
Extras get their own page, with a music player and viewers for PDFs, pictures and videos.
<br><br>
<a href="docs/admin/extras.md">Extras</a>
<br><br>
</td>
<td align="center" valign="top" width="50%">
<br>
<img src="docs/badges/feature-people.svg" width="48" height="48" alt="">
<br><br>
<b>For family and friends</b>
<br><br>
Invite others with a link. Everybody has an account, only admins edit.
<br><br>
<a href="docs/admin/users.md">Users and invitations</a>
<br><br>
</td>
</tr>
</table>

<details>
<summary><b>Everything it can do</b></summary>
<br>

| Topic | Details |
|---|---|
| **Formats** | 7z, ZIP and unpacked portable games. Installers and disc images cannot be installed yet. |
| **Library** | Shows only games that are identified and ready to install, the rest waits for admins in an [area of its own](docs/admin/games-folder.md#from-folder-to-library) |
| **Folders** | [Any number](docs/admin/games-folder.md#more-folders), with title, edition and year from the name |
| **GOG** | Games from GOG are recognized by their files |
| **Covers** | From the folder, SteamGridDB, Steam or GOG, IGDB if set up, otherwise a drawing |
| **Descriptions** | [Optionally written by an AI](docs/admin/ai-texts.md) of your choice, compared with the sources before they are saved |
| **Search** | The best match shown large, filters by genre |
| **Wishes** | Users [wish for missing games](docs/user/wishes.md), admins decide, and Archieve ticks them off when the game is in the library |
| **Downloads** | [Continue](docs/user/windows-client.md#interrupted-downloads) in the middle of an archive, unpacked games are sent compressed |
| **From anywhere** | [Start an installation](docs/user/install-from-web.md) on your PC from the browser or phone |
| **Updates** | The Windows client [updates itself](docs/user/windows-client.md#new-versions-of-the-client) from your server |
| **Backup** | The database is [copied every day](docs/admin/backup-and-updates.md) and restored by itself if it is damaged |
| **Display** | Light and dark |

</details>

## Screenshots

All screenshots show a made-up collection.

<table>
<tr>
<td width="50%"><img src="docs/screenshots/game-light.webp" alt="The page of a game"></td>
<td width="50%"><img src="docs/screenshots/client-game-light.webp" alt="A game in the client, with the bar of installed games"></td>
</tr>
<tr>
<td><img src="docs/screenshots/versions-light.webp" alt="Facts and versions of a game"></td>
<td><img src="docs/screenshots/soundtrack-light.webp" alt="A soundtrack with the player"></td>
</tr>
</table>

<details>
<summary><b>More screenshots</b></summary>
<br>

<table>
<tr>
<td width="50%"><img src="docs/screenshots/client-library-dark.webp" alt="The library in the client, dark"></td>
<td width="50%"><img src="docs/screenshots/search-dark.webp" alt="Search results, dark"></td>
</tr>
<tr>
<td><img src="docs/screenshots/matching-light.webp" alt="Games without a match, with their suggestions"></td>
<td><img src="docs/screenshots/users-light.webp" alt="Users and invitations"></td>
</tr>
</table>

</details>

## Quick start

You need a server or NAS with Docker and Compose, on amd64 or arm64.

```sh
git clone https://github.com/Jeansy91/archieve.git
cd archieve
mkdir -p games
docker compose pull
docker compose up -d
```

Open `http://<your-server>:8080` and create your admin account. The page asks for a token, which is in the log:

```sh
docker compose logs archieve
```

Put a game into `games`, for example as `games/Nordlicht (2019)/v1.0.7z`. Let Archieve, which runs as user 1654, save covers next to your games:

```sh
sudo setfacl -R -m u:1654:rwX,d:u:1654:rwX games
```

Then open **Verwaltung** (administration) and click **Ordner einlesen** (read the folders). The library shows a game once it is matched and an admin has released it under **Verwaltung** > **Spiele**, see [from folder to library](docs/admin/games-folder.md#from-folder-to-library).

Is your collection somewhere else? Write `ARCHIEVE_GAMES_PATH=/path/to/games` into a file named `.env` and run `docker compose up -d` again. User 1654 needs access, see [write permission](docs/admin/games-folder.md#write-permission).

To install and play, get the [Windows client](docs/user/windows-client.md): click **Client** at the top of the page.

<details>
<summary><b>Names of folders and files</b></summary>
<br>

```
games/
  Kilometer Null [Gold Edition] (2021)/
    Extras/
      Manual/
      Soundtrack/
    v1.0.7z                 complete version
    v1.0-to-v1.1.7z         update
    v1.1-linux.7z           version for Linux
```

More: [games folder](docs/admin/games-folder.md), [versions](docs/admin/versions.md), [extras](docs/admin/extras.md).

</details>

<details>
<summary><b>Image tags</b></summary>
<br>

| Tag | Contents |
|---|---|
| `latest` | the newest release |
| `0.1.0` | that exact release |
| `0.1` | patch releases of 0.1 |
| `edge` | the current `main` branch |

`ARCHIEVE_VERSION` in `.env` selects the tag. Images are published at `ghcr.io/jeansy91/archieve`.

</details>

<details>
<summary><b>Configuration</b></summary>
<br>

| Variable | Default | Meaning |
|---|---|---|
| `ARCHIEVE_GAMES_PATH` | `./games` | your games folder |
| `ARCHIEVE_STEAMGRIDDB_KEY` | unset | free key for more covers |
| `ARCHIEVE_TRUSTED_PROXIES` | unset | needed behind a reverse proxy |

All of them: [configuration](docs/admin/configuration.md).

</details>

<details>
<summary><b>Access from outside</b></summary>
<br>

Archieve has no HTTPS of its own. Use a VPN or a reverse proxy, see [reverse proxy and HTTPS](docs/admin/reverse-proxy.md) for Caddy, nginx and Traefik.

</details>

<details>
<summary><b>Updates and backups</b></summary>
<br>

```sh
git pull
docker compose pull
docker compose up -d
```

Accounts are the only thing that exists solely in the database. It is copied every day, best to another drive: [backup and updates](docs/admin/backup-and-updates.md).

</details>

## Privacy

There is no telemetry. To find covers and texts, your server sends the titles of your games to Steam, GOG, Wikidata and Wikipedia, and to SteamGridDB if you set a key. If you set up IGDB, it gets titles and search texts, and Twitch the access data. An AI gets titles and the texts found only if you set one up. More: [privacy and security](docs/admin/privacy.md).

## Planned

Dependencies such as Visual C++ and DirectX, running GOG installers, older consoles in the browser and downloads from a GOG account. None of this exists yet, see the [roadmap](docs/architecture.md#roadmap).

## Documentation

- [Admin guide](docs/admin/index.md) and [user guide](docs/user/index.md), German in [docs/de](docs/de/admin/index.md)
- [Architecture](docs/architecture.md)
- [Changelog](CHANGELOG.md)

## Contributing

Contributions are welcome, see [CONTRIBUTING.md](CONTRIBUTING.md). It also explains the development setup and the tests.

## Security

Please report security issues privately as described in [SECURITY.md](SECURITY.md).

## Support

Archieve is free. If it is useful to you, you can support its development.

<a href="https://ko-fi.com/jeansy91"><picture><source media="(prefers-color-scheme: dark)" srcset="docs/badges/kofi-dark.svg"><img src="docs/badges/kofi.svg" height="56" alt="Support on Ko-fi"></picture></a>

## License

Archieve is licensed under the [GNU Affero General Public License v3.0](LICENSE). Libraries under other licences are listed in [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).

Archieve is not affiliated with Valve, GOG, SteamGridDB, Wikimedia, IGDB, Twitch or any other company named here. It contains no games. Share games only with people who are allowed to use them.
