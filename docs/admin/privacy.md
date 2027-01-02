# Privacy and security

There is no telemetry, no account with us and no cloud. Your browser and the client talk only to your server, also for updates of the client.

## What leaves your server

| To | When | What |
|---|---|---|
| Steam, GOG | for each game | the title, to find covers, details and texts |
| Steam, GOG, Wikidata | when somebody searches for a [wish](wishes.md) | the search text |
| Steam, GOG | for prices of wishes, at most once a day | the number or title of the game |
| Wikidata | for each game | the title, to find games that are called differently at Steam or GOG |
| SteamGridDB | only with your key | the title |
| Twitch | only if you set up [IGDB](metadata.md#igdb) | its Client-ID and Client-Secret |
| IGDB | only if you set it up | the title of uncertain games and of games whose texts are collected, and the search text on the matching page |
| The AI provider you choose | only if you set it up | title, edition and the texts found |

Wikipedia is not asked any more.

These services also see the address of your internet connection. For a single game you can prevent the lookup by marking no entry in its [matching](metadata.md#matching), but the first lookup happens soon after the game is added. There is no switch for the whole library yet.

Pictures and texts are downloaded once and then come from your server. The fonts do too.

## What is stored

- **Passwords** only as hashes (PBKDF2).
- **The key of the two-factor sign-in** in plain text in the database, because the server calculates the codes from it. Recovery codes only as hashes.
- **Passkeys** only as public keys, with their name, the address they belong to, and when they were made and last used. The secret part stays on the device.
- **Sessions** last 30 days and are renewed when used. Changing the password signs out all other devices.
- **Invitations** are valid for 7 days and for one account.
- **Wishes** with the names of those who share them. Only admins see the names.
- **The key for the AI** in plain text in `/data/ai.json`, readable only on the server. The app never shows it again.
- **The access to IGDB** (Client-ID and Client-Secret) in plain text in `/data/igdb.json`, readable only on the server. It is not in the database or its backups, and the app never shows it again.
- **PCs** on which their user has allowed [installing from the web](../user/install-from-web.md): name, install folders with free space, installed games and when the PC was last there. In the app, only the user sees them. They are deleted when the user switches it off or the PC is signed out.
- **The client** keeps its session in your Windows user folder, not encrypted.

Archieve does not record who plays what.

## Advice

- Do not put Archieve on the internet without HTTPS. A VPN is the safest way, see [reverse proxy and HTTPS](reverse-proxy.md).
- Invite only people you trust: every account can download every game.
- Share games only with people who are allowed to use them.

Please report security problems privately, see [SECURITY.md](../../SECURITY.md).
