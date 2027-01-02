# Sicherung und Updates

## Was wo liegt

| | Wo | Kommt von selbst zurück |
|---|---|---|
| Titel, Texte, Cover, Reihenfolge und Auswahl der Versionen, Startdateien | in den Spieleordnern | ja, aus den Ordnern |
| Konten, Einladungen und [Wünsche](wishes.md) | in der Datenbank | aus der täglichen Sicherung |
| Anbieter und Schlüssel der KI | `/data/ai.json` | nein, neu eingeben |
| Deine Spiele | in den Spieleordnern | nein, sichere sie selbst |

## Tägliche Sicherung

Archieve kopiert seine Datenbank einmal am Tag nach `/data/backups` und behält die letzten sieben Stände. Nach dem Einrichten gibt es innerhalb weniger Minuten die erste Kopie.

### Sicherungen auf ein anderes Laufwerk legen

Sonst sind sie mit der Datenbank verloren, wenn das Laufwerk ausfällt. Lege einen Ordner an, in den der Nutzer 1654 schreiben darf, und trage ihn in die `compose.override.yaml` ein:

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

Die Kopien enthalten die Prüfwerte der Passwörter und die Schlüssel der Zwei-Faktor-Anmeldung, gib sie nicht weiter.

## Wiederherstellen

Fehlt die Datenbank beim Start oder ist sie beschädigt, nimmt Archieve die neueste brauchbare Kopie und liest die Spieleordner neu ein. Du musst nur neu starten:

```sh
docker compose restart
```

Eine beschädigte Datenbank bleibt als `archieve.db.damaged` daneben liegen.

**Auf einem neuen Server:** Installiere Archieve, binde deine Spieleordner und den Ordner mit den Kopien wie vorher ein und starte es. Es findet keine Datenbank und nimmt die neueste Kopie.

**Zurück zu einem älteren Tag:** Halte Archieve an, setze diese Kopie an die Stelle der Datenbank und starte es wieder:

```sh
docker compose stop
docker compose run --rm --entrypoint sh archieve -c \
  'rm -f /data/archieve.db-wal /data/archieve.db-shm && cp /data/backups/archieve-2027-01-31.db /data/archieve.db'
docker compose up -d
```

## Aktualisieren

```sh
git pull
docker compose pull
docker compose up -d
```

Die Datenbank wird beim Start auf den neuen Stand gebracht. Das geht nur in eine Richtung, eine ältere Version kann sie danach nicht mehr lesen. Lies deshalb vor einer neuen Nebenversion das [Änderungsprotokoll](../../../CHANGELOG.md), und sichere die heutige Kopie aus `/data/backups`, wenn du zurückkönnen willst:

```sh
docker compose cp archieve:/data/backups ./archieve-backups
```

### Nach dem Update von 0.1.0 ist die Bibliothek kürzer

Das ist richtig so. Die Bibliothek zeigt jetzt nur [Spiele, die sich installieren lassen](games-folder.md#vom-ordner-in-die-bibliothek), und dafür braucht es eine Startdatei, die ein Admin bestätigt hat. Spiele, bei denen schon vorher eine festgelegt war, bleiben sichtbar. Für die anderen öffne **Verwaltung** > **Spiele** > **Ohne Installation** und klicke auf **Alle N freigeben**. Geh danach durch, was dort und unter **Nicht zugeordnet** übrig ist. Gleich nach dem Update muss Archieve erst in die Spiele sehen, die Liste füllt sich also nach und nach. Installierte Spiele funktionieren im Client währenddessen weiter.

Baust du das Image selbst, nimm `docker compose up -d --build` statt `pull` und `up`.

Die Windows-Clients [aktualisieren sich danach selbst](../user/windows-client.md#neue-versionen-des-clients) von deinem Server. Nur Version 0.1.0 des Clients musst du einmal [neu herunterladen](../user/windows-client.md#installieren) und über den alten installieren. Selbst gebaute Images enthalten keinen Client, dort bleibt es beim Herunterladen von Hand.
