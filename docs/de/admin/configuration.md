# Konfiguration

Archieve braucht wenige Einstellungen. Es sind Umgebungsvariablen.

## In der .env

Die Datei liegt neben der `compose.yaml`. Änderungen gelten nach `docker compose up -d`.

| Variable | Standard | Bedeutung |
|---|---|---|
| `ARCHIEVE_GAMES_PATH` | `./games` | dein Spieleordner auf dem Server |
| `ARCHIEVE_STEAMGRIDDB_KEY` | leer | kostenloser Schlüssel für [mehr Cover](metadata.md#cover) |
| `ARCHIEVE_VERSION` | `latest` | [Image-Tag](installation.md#image-tags) |

## In der compose.override.yaml

Andere Variablen kommen nur im Container an, wenn sie unter `environment` stehen:

```yaml
services:
  archieve:
    environment:
      ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE: 20
```

| Variable | Standard | Bedeutung |
|---|---|---|
| `ARCHIEVE_TRUSTED_PROXIES` | leer | Adressen oder Netze deines [Reverse Proxys](reverse-proxy.md), mit Komma getrennt |
| `ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE` | `10` | Anmeldeversuche pro Adresse und Minute |
| `ARCHIEVE_BACKUPS` | `/data/backups` | Ordner für die [Sicherungen der Datenbank](backup-and-updates.md), im Container |
| `TZ` | `Europe/Berlin` | Zeitzone, bestimmt, wann für die Sicherung ein neuer Tag beginnt |

## Ordner im Container

| Pfad | Inhalt |
|---|---|
| `/data` | Datenbank, Sicherungen, Cover, Schlüssel der KI, Zugang zu IGDB. Das ist das Volume `archieve-data`. |
| `/games` | dein Spieleordner |
| `/more-games/<name>` | [weitere Spieleordner](games-folder.md#weitere-ordner) |

Bindest du für `/data` einen eigenen Ordner ein, muss er dem Nutzer 1654 gehören.

## In der Weboberfläche

Die [KI](ai-texts.md) richtest du unter **Verwaltung** > **KI** ein, [IGDB](metadata.md#igdb) unter **Verwaltung** > **Quellen**. Alles zu einem einzelnen Spiel steht unter **Verwaltung** > **Spiele** oder in seiner [`game.nfo`](metadata.md#gamenfo).
