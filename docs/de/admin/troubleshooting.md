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

- Hast du unter **Verwaltung** > **Übersicht** auf **Ordner einlesen** geklickt? Von selbst schaut Archieve nicht nach.
- Hast du sie freigegeben? Siehe unten.
- Sieht der Container sie? `docker compose exec archieve ls /games`
- Gehört der Ordner jemand anderem? Der Nutzer 1654 muss ihn lesen dürfen, siehe [Schreibrecht](games-folder.md#schreibrecht).
- Namen, die mit `_` oder `.` beginnen, überspringt Archieve.

## Die Bibliothek ist leer oder Spiele fehlen

Die Bibliothek zeigt nur [Spiele, die sich installieren lassen](games-folder.md#vom-ordner-in-die-bibliothek). Nach einem Update von 0.1.0 ist sie leer oder kürzer, bis ein Admin sie freigegeben hat: **Verwaltung** > **Spiele** > **Ohne Installation** > **Alle N freigeben**. Die Seite eines einzelnen Spiels in der **Verwaltung** sagt, was noch fehlt.

## Archieve kann in Ordner nicht schreiben

Cover und Texte liegen dann nur in `/data` und nicht in den Spieleordnern. Gib dem Nutzer 1654 Zugriff: [Schreibrecht](games-folder.md#schreibrecht). Ist ein Ordner mit `:ro` am Ende eingebunden, entferne das.

## Falsches Cover oder falscher Text

Das Spiel ist dem falschen Eintrag zugeordnet. Öffne das Spiel unter **Verwaltung** > **Spiele** und wähle den richtigen mit **Ändern** unter **Zuordnung und Bilder**, siehe [Zuordnung](metadata.md#zuordnung). Es hilft, das Jahr in den Ordnernamen zu schreiben.

## Kein Cover

Gleich nach dem Hinzufügen vieler Spiele: abwarten, Steam erlaubt nur wenige Anfragen. Mit einem Schlüssel für [SteamGridDB](metadata.md#cover) findet Archieve mehr, und du kannst immer eine `cover.jpg` in den Ordner legen.

Bleiben viele Spiele unsicher oder ohne Cover, kann [IGDB](metadata.md#igdb) helfen.

## Die KI schreibt nichts

Die Seite **Verwaltung** > **KI** zeigt Probleme und Pausen. Spiele mit unsicherer Zuordnung lässt sie aus, siehe [was die KI schreiben darf](ai-texts.md#was-die-ki-schreiben-darf).

## „Nicht unterstützt“ oder „Wartet auf die GOG-Installation“

Im Ordner liegt nur ein Installer, ein Disc-Abbild oder ein unbekanntes Archiv. Archieve braucht eine portable Version als 7z, ZIP oder entpackt. Spiele mit einem Installer von GOG erscheinen von selbst, sobald der Client ihn ausführen kann.

## Zu viele Anmeldeversuche

Erlaubt sind zehn pro Minute und Adresse. Trifft es alle gleichzeitig, ist dein [Reverse Proxy](reverse-proxy.md#archieve-den-proxy-nennen) nicht eingetragen.

Nach fünf falschen Codes der [Zwei-Faktor-Anmeldung](../user/account.md#zwei-faktor-anmeldung) nimmt dieses Konto 15 Minuten lang keine Codes aus der App an. Wiederherstellungscodes gehen weiter. Im Protokoll steht dann der Name des Kontos. War es nicht der Besitzer, kennt jemand das Passwort, und es sollte geändert werden.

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

Lege danach das Admin-Konto mit dem [Token aus dem Protokoll](installation.md#starten) an und klicke unter **Verwaltung** > **Übersicht** auf **Ordner einlesen**.

## Der einzige Admin hat sein Handy verloren

Das schaltet die Zwei-Faktor-Anmeldung eines Kontos aus, hier `Alex`. Sonst ändert sich nichts, und der Server läuft weiter.

```sh
docker compose exec archieve dotnet Archieve.Server.dll --reset-two-factor "Alex"
```

Melde dich danach mit deinem Passwort an und richte sie neu ein. Das klappt für jedes Konto, und zwar für alle, die auf dem Server Befehle ausführen können.

## Einen Fehler melden

[Erstelle ein Issue](https://github.com/Jeansy91/archieve/issues/new/choose), auf Deutsch oder Englisch. Entferne private Angaben wie Namen und Adressen aus Protokollen und Bildern.
