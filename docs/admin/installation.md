# Installation

## What you need

- A server or NAS with Docker and the Compose plugin (`docker compose`), on amd64 or arm64
- A folder with your games
- For the client: Windows 10 or 11, 64 bit

## Start

```sh
git clone https://github.com/Jeansy91/archieve.git
cd archieve
mkdir -p games
docker compose pull
docker compose up -d
```

Open `http://<your-server>:8080` and create your admin account. The page asks for a token, so that nobody else can take over your new server. It is in the log:

```sh
docker compose logs archieve
```

The token works only until the first account exists. If you restart Archieve before that, there is a new one, so take the last one in the log.

## Add games

Put a game into `games`. How its folder should be named: [games folder](games-folder.md). If your games are somewhere else, see [use an existing folder](#use-an-existing-folder).

Archieve runs as user 1654 inside the container. Let it save covers and details next to your games:

```sh
sudo setfacl -R -m u:1654:rwX,d:u:1654:rwX games
```

This also covers games that you copy into the folder later. If `setfacl` is missing or not supported, see [write permission](games-folder.md#write-permission).

Then open **Verwaltung** in the top bar and click **Ordner einlesen** (read the folders) under **Übersicht**. The games do not appear in the library right away: first [release them](games-folder.md#from-folder-to-library).

## Use an existing folder

Create a file named `.env` next to `compose.yaml`:

```sh
ARCHIEVE_GAMES_PATH=/mnt/user/games
```

Apply it with `docker compose up -d`. User 1654 must be able to read this folder and should be able to write to it, see [write permission](games-folder.md#write-permission).

## Image tags

| Tag | Contents |
|---|---|
| `latest` | the newest release |
| `0.1.0` | that exact release |
| `0.1` | patch releases of 0.1 |
| `edge` | the current state of `main` |
| `sha-1a2b3c4` | a specific commit |

`ARCHIEVE_VERSION` in `.env` selects the tag. The image is `ghcr.io/jeansy91/archieve`.

### Try the newest state

`edge` is built from every change on `main` that passes the tests, before it is part of a release. Write `ARCHIEVE_VERSION=edge` into `.env` and run `docker compose pull` and `docker compose up -d`, also for every later update.

The [Windows client](../user/windows-client.md) that it offers can be older for a while, because that takes longer to build. Once it is ready, `edge` is published again with it.

The way back to `latest` may be blocked until the next release, because an older version cannot read a newer database. So [save a copy](backup-and-updates.md#update) before you switch.

## Another port

The port is the first number under `ports` in `compose.yaml`. To keep your changes out of that file, create `compose.override.yaml`:

```yaml
services:
  archieve:
    ports: !override
      - "9000:8080"
```

## Build it yourself

```sh
docker compose up -d --build
```

This builds the image from the files in the folder instead of downloading it.

## Next steps

- [Name your folders](games-folder.md), read them in and release the games
- [Invite others](users.md)
- [Install the Windows client](../user/windows-client.md)
- [Put the backups on another drive](backup-and-updates.md#put-the-copies-on-another-drive)
