# Troubleshooting

The log often says what is wrong:

```sh
docker compose logs --tail 100 archieve
```

## The page does not open

Check with `docker compose ps` whether the container is running and `healthy`. If another program uses port 8080, [choose another one](installation.md#another-port).

## The setup token is not accepted

Take the last one in the log, every restart without an account creates a new one: `docker compose logs archieve`. If there is none, an account already exists. Then the page asks you to sign in.

## No games appear

- Have you clicked **Ordner einlesen**? Archieve does not look by itself.
- Does the container see them? `docker compose exec archieve ls /games`
- Does the folder belong to somebody else? User 1654 must be able to read it, see [write permission](games-folder.md#write-permission).
- Names that start with `_` or `.` are skipped.

## Archieve cannot write into folders

Covers and texts are then only in `/data` and not in the games folders. Give user 1654 access: [write permission](games-folder.md#write-permission). If a folder is mounted with `:ro` at the end, remove that.

## Wrong cover or wrong text

The game is matched with the wrong entry. Choose the right one with **Texte und Bilder auswählen** on the game's page, see [matching](metadata.md#matching). It helps to put the year into the folder's name.

## No cover

Right after adding many games: wait, Steam allows only a few requests. A key for [SteamGridDB](metadata.md#covers) finds more, and you can always put a `cover.jpg` into the folder.

## The AI writes nothing

The page **KI** shows problems and pauses. Games with an uncertain match are left out, see [what the AI may write](ai-texts.md#what-the-ai-may-write).

## "Installieren: Noch nicht möglich"

There is only an installer, a disc image or an archive of an unknown kind in the folder. Archieve needs a portable version as 7z, ZIP or unpacked.

## Too many sign-in attempts

Ten per minute and address are allowed. If this happens to everybody at once, your [reverse proxy](reverse-proxy.md#tell-archieve-about-the-proxy) is not entered.

## The client

See [Windows client](../user/windows-client.md#if-something-does-not-work).

## The only admin has forgotten the password

This deletes all accounts, and the copies of the database. Your games, covers and texts stay, because they are in the folders.

```sh
docker compose stop
docker compose run --rm --entrypoint sh archieve -c \
  'rm -f /data/archieve.db* /data/backups/archieve-*.db'
docker compose up -d
```

Then create the admin account with the [token from the log](installation.md#start) and click **Ordner einlesen**.

## Report a bug

[Open an issue](https://github.com/Jeansy91/archieve/issues/new/choose), in English or German. Please remove private details such as names and addresses from logs and screenshots.
