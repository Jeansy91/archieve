# Installation

## Was du brauchst

- Einen Server oder ein NAS mit Docker und dem Compose-Plugin (`docker compose`), mit amd64 oder arm64
- Einen Ordner mit deinen Spielen
- Für den Client: Windows 10 oder 11, 64 Bit

## Starten

```sh
git clone https://github.com/Jeansy91/archieve.git
cd archieve
mkdir -p games
docker compose pull
docker compose up -d
```

Öffne `http://<dein-server>:8080` und lege dein Admin-Konto an. Die Seite fragt nach einem Token, damit niemand sonst deinen neuen Server übernehmen kann. Es steht im Protokoll:

```sh
docker compose logs archieve
```

Das Token gilt nur, bis es das erste Konto gibt. Startest du Archieve vorher neu, gibt es ein neues. Nimm also das letzte im Protokoll.

## Spiele hinzufügen

Lege ein Spiel in den Ordner `games`. Wie sein Ordner heißen sollte, steht unter [Spieleordner](games-folder.md). Liegen deine Spiele woanders, siehe [vorhandenen Ordner verwenden](#vorhandenen-ordner-verwenden).

Archieve läuft im Container als Nutzer 1654. Erlaube ihm, Cover und Angaben neben deine Spiele zu legen:

```sh
sudo setfacl -R -m u:1654:rwX,d:u:1654:rwX games
```

Das gilt auch für Spiele, die du später in den Ordner kopierst. Fehlt `setfacl` oder wird es nicht unterstützt, siehe [Schreibrecht](games-folder.md#schreibrecht).

Öffne dann oben die **Verwaltung** und klicke unter **Übersicht** auf **Ordner einlesen**. In der Bibliothek erscheinen die Spiele noch nicht sofort: [Gib sie zuerst frei](games-folder.md#vom-ordner-in-die-bibliothek).

## Vorhandenen Ordner verwenden

Lege neben der `compose.yaml` eine Datei `.env` an:

```sh
ARCHIEVE_GAMES_PATH=/mnt/user/spiele
```

Mit `docker compose up -d` gilt die Änderung. Der Nutzer 1654 muss den Ordner lesen und sollte darin schreiben dürfen, siehe [Schreibrecht](games-folder.md#schreibrecht).

## Image-Tags

| Tag | Inhalt |
|---|---|
| `latest` | die neueste Version |
| `0.1.0` | genau diese Version |
| `0.1` | Fehlerkorrekturen zu 0.1 |
| `edge` | der aktuelle Stand von `main` |
| `sha-1a2b3c4` | ein bestimmter Commit |

`ARCHIEVE_VERSION` in der `.env` wählt den Tag. Das Image heißt `ghcr.io/jeansy91/archieve`.

### Den neuesten Stand ausprobieren

`edge` entsteht aus jeder Änderung auf `main`, die die Tests besteht, noch vor der nächsten Version. Schreibe `ARCHIEVE_VERSION=edge` in die `.env` und führe `docker compose pull` und `docker compose up -d` aus, auch für jedes spätere Update.

Der [Windows-Client](../user/windows-client.md) darin kann eine Weile älter sein, weil sein Bau länger dauert. Ist er fertig, erscheint `edge` noch einmal mit ihm.

Zurück zu `latest` geht es unter Umständen erst mit der nächsten Version, weil eine ältere Version eine neuere Datenbank nicht lesen kann. [Sichere deshalb eine Kopie](backup-and-updates.md#aktualisieren), bevor du wechselst.

## Anderer Port

Der Port ist die erste Zahl unter `ports` in der `compose.yaml`. Damit deine Änderungen nicht in dieser Datei stehen, lege eine `compose.override.yaml` an:

```yaml
services:
  archieve:
    ports: !override
      - "9000:8080"
```

## Selbst bauen

```sh
docker compose up -d --build
```

Das baut das Image aus den Dateien im Ordner, statt es herunterzuladen.

## Wie es weitergeht

- [Ordner benennen](games-folder.md), einlesen und Spiele freigeben
- [Andere einladen](users.md)
- [Windows-Client installieren](../user/windows-client.md)
- [Sicherungen auf ein anderes Laufwerk legen](backup-and-updates.md#sicherungen-auf-ein-anderes-laufwerk-legen)
