# Fehlerbehebung

Oft steht im Protokoll, was los ist:

```sh
docker compose logs --tail 100 archieve
```

## Die Seite öffnet sich nicht

Prüfe mit `docker compose ps`, ob der Container läuft und `healthy` ist. Nutzt ein anderes Programm den Port 8080, [wähle einen anderen](installation.md#anderer-port).

## Das Token zum Einrichten wird nicht angenommen

Nimm das letzte im Protokoll, denn jeder Neustart ohne Konto erzeugt ein neues: `docker compose logs archieve`. Steht dort keines, gibt es schon ein Konto. Die Seite fragt dann nach deiner Anmeldung.

## Es erscheinen keine Spiele

- Hast du auf **Ordner einlesen** geklickt? Von selbst schaut Archieve nicht nach.
- Sieht der Container sie? `docker compose exec archieve ls /games`
- Gehört der Ordner jemand anderem? Der Nutzer 1654 muss ihn lesen dürfen, siehe [Schreibrecht](games-folder.md#schreibrecht).
- Namen, die mit `_` oder `.` beginnen, überspringt Archieve.

## Archieve kann in Ordner nicht schreiben

Cover und Texte liegen dann nur in `/data` und nicht in den Spieleordnern. Gib dem Nutzer 1654 Zugriff: [Schreibrecht](games-folder.md#schreibrecht). Ist ein Ordner mit `:ro` am Ende eingebunden, entferne das.

## Falsches Cover oder falscher Text

Das Spiel ist dem falschen Eintrag zugeordnet. Wähle den richtigen mit **Texte und Bilder auswählen** auf der Seite des Spiels, siehe [Zuordnung](metadata.md#zuordnung). Es hilft, das Jahr in den Ordnernamen zu schreiben.

## Kein Cover

Gleich nach dem Hinzufügen vieler Spiele: abwarten, Steam erlaubt nur wenige Anfragen. Mit einem Schlüssel für [SteamGridDB](metadata.md#cover) findet Archieve mehr, und du kannst immer eine `cover.jpg` in den Ordner legen.

## Die KI schreibt nichts

Die Seite **KI** zeigt Probleme und Pausen. Spiele mit unsicherer Zuordnung lässt sie aus, siehe [was die KI schreiben darf](ai-texts.md#was-die-ki-schreiben-darf).

## „Installieren: Noch nicht möglich“

Im Ordner liegt nur ein Installer, ein Disc-Abbild oder ein unbekanntes Archiv. Archieve braucht eine portable Version als 7z, ZIP oder entpackt.

## Zu viele Anmeldeversuche

Erlaubt sind zehn pro Minute und Adresse. Trifft es alle gleichzeitig, ist dein [Reverse Proxy](reverse-proxy.md#archieve-den-proxy-nennen) nicht eingetragen.

## Der Client

Siehe [Windows-Client](../user/windows-client.md#wenn-etwas-nicht-klappt).

## Der einzige Admin hat sein Passwort vergessen

Das löscht alle Konten und die Sicherungen der Datenbank. Deine Spiele, Cover und Texte bleiben, weil sie in den Ordnern liegen.

```sh
docker compose stop
docker compose run --rm --entrypoint sh archieve -c \
  'rm -f /data/archieve.db* /data/backups/archieve-*.db'
docker compose up -d
```

Lege danach das Admin-Konto mit dem [Token aus dem Protokoll](installation.md#starten) an und klicke auf **Ordner einlesen**.

## Einen Fehler melden

[Erstelle ein Issue](https://github.com/Jeansy91/archieve/issues/new/choose), auf Deutsch oder Englisch. Entferne private Angaben wie Namen und Adressen aus Protokollen und Bildern.
