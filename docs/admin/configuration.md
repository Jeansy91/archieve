# Configuration

Archieve needs few settings. They are environment variables.

## In .env

The file lies next to `compose.yaml`. Apply changes with `docker compose up -d`.

| Variable | Default | Meaning |
|---|---|---|
| `ARCHIEVE_GAMES_PATH` | `./games` | your games folder on the server |
| `ARCHIEVE_STEAMGRIDDB_KEY` | unset | free key for [more covers](metadata.md#covers) |
| `ARCHIEVE_VERSION` | `latest` | [image tag](installation.md#image-tags) |

## In compose.override.yaml

Other variables reach the container only if they are listed under `environment`:

```yaml
services:
  archieve:
    environment:
      ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE: 20
```

| Variable | Default | Meaning |
|---|---|---|
| `ARCHIEVE_TRUSTED_PROXIES` | unset | addresses or networks of your [reverse proxy](reverse-proxy.md), separated by commas |
| `ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE` | `10` | sign-in attempts per address and minute |
| `ARCHIEVE_BACKUPS` | `/data/backups` | folder for the [copies of the database](backup-and-updates.md), inside the container |
| `TZ` | `Europe/Berlin` | time zone, decides when a new day starts for the backup |

## Folders in the container

| Path | Contents |
|---|---|
| `/data` | database, backups, covers, the key for the AI, the access to IGDB. This is the volume `archieve-data`. |
| `/games` | your games folder |
| `/more-games/<name>` | [more games folders](games-folder.md#more-folders) |

If you use a folder of your own for `/data`, it must belong to user 1654.

## In the web app

The [AI](ai-texts.md) is set up under **Verwaltung** > **KI**, [IGDB](metadata.md#igdb) under **Verwaltung** > **Quellen**. Everything about a single game is under **Verwaltung** > **Spiele** or in its [`game.nfo`](metadata.md#gamenfo).
