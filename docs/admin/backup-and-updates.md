# Backup and updates

## What is where

| | Where | Comes back by itself |
|---|---|---|
| Titles, texts, covers, order and choice of versions, start files | in the games folders | yes, from the folders |
| Accounts, invitations and [wishes](wishes.md) | in the database | from the daily copy |
| Provider and key of the AI | `/data/ai.json` | no, enter it again |
| Your games | in the games folders | no, back them up yourself |

## Daily copy

Archieve copies its database once a day to `/data/backups` and keeps the last seven. Right after the setup there is a first one within a few minutes.

### Put the copies on another drive

Otherwise they are lost together with the database if the drive fails. Create a folder that user 1654 can write to and add it in `compose.override.yaml`:

```yaml
services:
  archieve:
    volumes:
      - /mnt/backup/archieve:/data/backups
```

```sh
sudo mkdir -p /mnt/backup/archieve
sudo chown 1654:1654 /mnt/backup/archieve
docker compose up -d
```

The copies contain the hashes of the passwords and the keys of the two-factor sign-in, so do not pass them on.

## Restore

If the database is missing or damaged when Archieve starts, it takes the newest usable copy and reads the games folders in again. You only have to restart:

```sh
docker compose restart
```

A damaged database stays next to it as `archieve.db.damaged`.

**On a new server:** install Archieve, mount your games folders and the folder with the copies as before, then start it. It finds no database and takes the newest copy.

**To go back to an older day**, stop Archieve, put that copy in place of the database and start again:

```sh
docker compose stop
docker compose run --rm --entrypoint sh archieve -c \
  'rm -f /data/archieve.db-wal /data/archieve.db-shm && cp /data/backups/archieve-2027-01-31.db /data/archieve.db'
docker compose up -d
```

## Update

```sh
git pull
docker compose pull
docker compose up -d
```

The database is brought up to date at the start. That goes in one direction only, an older version cannot read it afterwards. So read the [changelog](../../CHANGELOG.md) before a new minor version, and save today's copy from `/data/backups` if you want to be able to go back:

```sh
docker compose cp archieve:/data/backups ./archieve-backups
```

### The library is shorter after updating from 0.1.0

This is expected. The library now shows only [games that are ready to install](games-folder.md#from-folder-to-library), and that needs a start file that an admin has confirmed. Games that had one set before stay visible. For the others, open **Verwaltung** > **Spiele** > **Ohne Installation** and click **Alle N freigeben** (release all N). Then go through what is left there and under **Nicht zugeordnet**. Right after the update Archieve first has to look into the games, so the list fills little by little. Installed games keep working in the client meanwhile.

If you build the image yourself, use `docker compose up -d --build` instead of `pull` and `up`.

The Windows clients then [update themselves](../user/windows-client.md#new-versions-of-the-client) from your server. Only version 0.1.0 of the client has to be [downloaded again](../user/windows-client.md#install-it) once and installed over the old one. Images that you have built yourself contain no client, so there you keep downloading it by hand.
