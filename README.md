# Archieve

Selbstgehostete Spielebibliothek für dich, Familie und Freunde. Der Name verbindet *Archive* und *Achieve*.

**Stand:** Etappe 2 von 7. Es gibt Konten, Einladungen und eine Bibliothek, die deinen Spieleordner einliest. Jedes Spiel hat eine eigene Seite mit Beschreibung und Bildern.

## Starten

Du brauchst Docker mit Compose.

```bash
git clone https://github.com/Jeansy91/archieve.git
cd archieve
docker compose up -d --build
```

Öffne dann `http://<dein-server>:8080` und lege dein Admin-Konto an. Mach das gleich nach dem Start: Wer die Seite zuerst öffnet, wird Admin.

## Spiele hinzufügen

Lege deine Spiele in den Ordner `games` neben der `compose.yaml`, jedes Spiel als eigenen Unterordner oder als ZIP- oder 7z-Datei. Der Name des Unterordners oder der Datei wird zum Titel. Klicke dann in der Bibliothek auf **Ordner einlesen**.

Liegen deine Spiele woanders, schreibe den Pfad in eine Datei `.env` neben der `compose.yaml` und starte mit `docker compose up -d` neu:

```
ARCHIEVE_GAMES_PATH=/mnt/user/spiele
```

### Weitere Spieleordner

Du kannst beliebig viele Ordner einlesen. Lege dafür neben der `compose.yaml` eine Datei `compose.override.yaml` an, mit einer Zeile pro Ordner:

```yaml
services:
  archieve:
    volumes:
      - /mnt/user/Games - GoG:/more-games/gog
      - /mnt/user/Alte Spiele:/more-games/alt
```

Vor dem Doppelpunkt steht der Pfad auf deinem Server, hinter `/more-games/` ein Name deiner Wahl. Ändere diesen Namen später nicht, sonst hält Archieve die Spiele darin für neue. Starte mit `docker compose up -d` neu und lies die Ordner ein. Entfernst du eine Zeile, verschwinden ihre Spiele beim nächsten Einlesen aus der Bibliothek.

Ob ein Spiel von GOG stammt, erkennt Archieve selbst, egal in welchem Ordner es liegt: an den Installern von GOG und an der Datei `goggame-….info` in installierten Spielen. In eine 7z-Datei schaut es dafür nicht hinein. Installer von GOG zeigt Archieve schon an, installieren kann es sie noch nicht.

Unterordner, deren Name mit `_` oder `.` beginnt, überspringt Archieve, etwa `_Redistributables`.

An deinen Spieldateien ändert Archieve nichts. Es legt nur Bilder und die Datei `game.nfo` dazu, siehe [Angaben und Bilder im Spielordner](#angaben-und-bilder-im-spielordner). Dafür muss der Nutzer 1654 die Ordner lesen und darin schreiben dürfen. Fehlt ein Spiel beim nächsten Einlesen, verschwindet es aus der Bibliothek. Ist es wieder da, taucht es wieder auf.

### Versionen und Updates

Im Ordner eines Spiels liegt jede Version als 7z, als ZIP oder entpackt in einem Unterordner. Der Name sagt, was es ist:

| Name | Bedeutung |
| --- | --- |
| `v1.2.7z` | vollständige Version 1.2 |
| `v1.1-to-v1.2.7z` | Update, das nur die Änderungen von 1.1 zu 1.2 enthält |
| `v1.2-linux.7z`, `v1.2-mac.7z` | Version für Linux oder Mac, sonst gilt Windows |

Ein entpacktes Spiel darf auch direkt im Ordner des Spiels liegen. Archieve sortiert die Versionen nach ihrer Nummer. Passen die Nummern nicht zusammen, etwa `b7` und `v2.1`, gilt die Version als neu, zu der die Updates führen, sonst die mit dem jüngsten Dateidatum. Admins können die Reihenfolge auf der Seite des Spiels jederzeit selbst festlegen. Unterordner wie `Portal - Soundtrack`, `Installer` und `Crack` gehören nicht zum Spiel. Liegt nur ein ISO oder ein Installer im Ordner, zeigt Archieve das Spiel an, kann es aber noch nicht installieren.

### Namen und Editionen

Am besten benennst du Spiele nach dem Muster `Gothic II [Gold Edition] (2003)`. Archieve macht daraus Titel, Edition und Jahr. Edition und Jahr darfst du weglassen. Danach gilt, was in der Datei `game.nfo` steht. Admins können die Edition auf der Seite des Spiels angeben, ändern und entfernen. Benennst du einen Ordner um, erkennt Archieve das Spiel wieder.

### Zuordnung

Jeder Ordner ist ein Spiel. Am besten heißt er `Titel (Jahr)` oder `Titel [Edition] (Jahr)`, zum Beispiel `Portal (2007)`. Archieve sucht dazu den passenden Eintrag bei Steam, GOG oder, wenn kein Shop das Spiel hat, bei Wikidata. Auch deutsche Titel wie „Die Gilde 2“ findet es so. Alles, was aus dem Netz kommt, folgt diesem Eintrag: Cover, Banner, Logo, Screenshots, Genre, Entwickler und Texte.

- **Sicher** ist ein Eintrag, wenn Name und Erscheinungsjahr passen. Gibt es Original und Neuauflage unter demselben Namen, entscheidet das Jahr im Ordnernamen. Findet Archieve nichts Sicheres, probiert es von selbst andere Schreibweisen, etwa mit `3` statt `III` oder ohne Untertitel.
- **Unsicher** ist alles andere. Dann zeigt Archieve vorläufig die beste Vermutung, die KI schreibt dafür aber keinen Text.

Admins sehen die unsicheren Spiele in der oberen Leiste unter **Zuordnung** und können auch auf der Seite jedes Spiels den Eintrag wählen: aus den Vorschlägen, über die Suche, mit der Adresse einer Seite bei Steam, GOG, Wikipedia oder Wikidata, oder **kein Eintrag**. Dann sucht Archieve für das Spiel nichts mehr im Netz. Deine Wahl ändert Archieve nie von selbst. Sie steht in der `game.nfo` (`<source match="manual">steam:400</source>`) und übersteht so auch eine neue Datenbank. Du kannst den Eintrag auch dort von Hand ändern.

Wählst du einen anderen Eintrag, entfernt Archieve, was es für den alten geladen hat, und lädt alles neu. Deine eigenen Texte und Bilder bleiben. Welche Bilder es selbst gespeichert hat, merkt es sich in der `game.nfo`. Bei Bildern, von denen es das nicht weiß, etwa aus einer früheren Version, kannst du beim Wählen entscheiden, ob sie ersetzt werden sollen. Ersetzt werden sie nur, wenn der neue Eintrag ein Bild dieser Art hat. Deine Zustimmung gilt nur für die Bilder, die beim Wählen schon da waren. Ein Bild, das du nach dem Speichern verändert hast, bleibt immer.

Benennst du einen Ordner so um, dass sich Titel oder Jahr ändern, sucht Archieve neu, außer du hattest den Eintrag selbst gewählt.

### Angaben und Bilder im Spielordner

Was Archieve über ein Spiel weiß, speichert es im Ordner des Spiels:

```
Gothic II [Gold Edition] (2003)/
  v2.7.7z
  game.nfo
  cover.jpg
  banner.jpg
  logo.png
  Screenshots/
    01.jpg
```

Der Ordner hat Vorrang vor der Datenbank. Du kannst also alles von Hand ändern und danach die Ordner neu einlesen:

- **Bilder:** Lege ein eigenes Bild mit demselben Namen hinein, als `.jpg`, `.png` oder `.webp` bis 10 MB. `folder.jpg` gilt auch als Cover. Eigene Bilder überschreibt Archieve nie, außer du verlangst es beim Wählen eines anderen Eintrags, siehe [Zuordnung](#zuordnung). In `Screenshots` zählen die ersten zwölf Bilder nach Name.
- **`game.nfo`** ist eine XML-Datei mit Titel, Edition, Jahr, Genre, Entwickler, Beschreibung (`description` auf Deutsch, `description_en` auf Englisch, beide in Markdown) und deiner Reihenfolge der Versionen. Änderst du eine Beschreibung darin, gilt sie als deine eigene und wird nie überschrieben. In `startfiles` kann stehen, welche Datei das Spiel startet, getrennt nach `windows`, `linux` und `mac`, zum Beispiel `<startfiles><windows>Bin/Game.exe</windows></startfiles>`. Der Pfad gilt ab dem Ordner des installierten Spiels. Ein leeres Element heißt: gibt es nicht. Fehlt es, lässt Archieve den bisherigen Wert stehen. Eigene Elemente bleiben erhalten. Liegt dort schon eine `game.nfo` von einem anderen Programm, rührt Archieve sie nicht an.

Bei einem Spiel, das nur aus einer ZIP- oder 7z-Datei besteht, liegt alles daneben: `Portal.nfo`, `Portal.jpg`, `Portal-banner.jpg`, `Portal-logo.png`, `Portal-screenshot-01.jpg`.

Darf Archieve in einen Ordner nicht schreiben, funktioniert alles andere weiter. Nach dem Einlesen sagt es dir, wie viele Ordner das betrifft.

### Extras

Soundtracks, Handbücher und Ähnliches legst du im Ordner des Spiels unter `Extras` ab, mit einem Ordner pro Art:

```
Anno 1800 (2019)/
  v1.0.7z
  Extras/
    Soundtrack/
    Manual/
    Artbook/
```

Es gibt `Soundtrack`, `Manual`, `Guide`, `Artbook`, `Artwork`, `Wallpaper`, `Avatar`, `Poster`, `Map`, `Comic`, `Book`, `Video` und `Other`. Groß- und Kleinschreibung ist bei diesen Ordnern egal. Mehrere von einer Art trennst du mit Unterordnern, etwa `Extras/Soundtrack/Volume I`. Andere Ordner unter `Extras` erscheinen bei **Sonstiges**.

Jedes Spiel mit Extras bekommt dafür eine eigene Seite. Dort kann jeder Nutzer Bilder, PDFs, Musik (`mp3`, `flac`, `wav`, `ogg`, `m4a`) und Videos (`mp4`, `webm`) direkt ansehen und anhören. Alles andere lädt man herunter. Extras gehören nicht zum Spiel und werden nicht mit installiert.

Jeder Ordner mit Musik ist ein Album. Titel, Interpret und Reihenfolge kommen aus den Musikdateien, sonst aus den Dateinamen. Als Cover dient ein Bild im selben Ordner (am besten `cover.jpg`) oder das Bild in den Musikdateien.

### Cover, Banner und Logo

Jedes Spiel hat ein Bild. Archieve nimmt das erste, das es findet:

1. das Cover im Ordner des Spiels
2. SteamGridDB, wenn du einen Schlüssel einträgst
3. den Shop, zu dem der [Eintrag](#zuordnung) des Spiels gehört, Steam oder GOG
4. sonst eine Zeichnung

Banner und Logo für die Seite des Spiels holt es bei Steam, sonst bei SteamGridDB.

SteamGridDB hat die größte Auswahl, auch für alte Konsolenspiele. Der Schlüssel ist kostenlos: Melde dich auf [steamgriddb.com](https://www.steamgriddb.com) an, erstelle ihn in den Einstellungen unter **API** und schreibe ihn in die Datei `.env`:

```
ARCHIEVE_STEAMGRIDDB_KEY=dein-schluessel
```

Passt ein Cover nicht, prüfe zuerst die [Zuordnung](#zuordnung). Sonst lege ein eigenes Bild dazu und lies den Ordner neu ein. Nach dem ersten Einlesen vieler Spiele erscheinen die Cover nach und nach, weil Steam nur wenige Anfragen erlaubt. Für die Suche schickt dein Server die Titel der Spiele an diese Seiten, auch an Wikidata und Wikipedia.

### Beschreibung und Bilder

Archieve holt Genre, Erscheinungsjahr und Bilder vom [Eintrag](#zuordnung) des Spiels und speichert sie im Ordner des Spiels. Beschreibungen sammelt es auf Deutsch und Englisch aus Steam, GOG und Wikipedia (gefunden über Wikidata), soweit sie zu diesem Eintrag passen. Gezeigt wird der aufgeräumte Text der ersten Quelle in dieser Reihenfolge. Das läuft langsam im Hintergrund, etwa zehn Spiele pro Minute, weil Steam nur wenige Anfragen erlaubt. Öffnest du ein Spiel vorher, kommt es sofort dran. Nach dem Genre kannst du die Bibliothek filtern.

Jedes Konto hat eine Sprache für Beschreibungen, Deutsch oder Englisch. Fehlt ein Text in dieser Sprache, zeigt Archieve den anderen. Du wählst sie mit einem Klick auf deinen Namen.

Admins können die Beschreibung auf der Seite des Spiels selbst schreiben, in Markdown. Die gefundene bleibt gespeichert und lässt sich jederzeit zurückholen. Bilder in Markdown zeigt Archieve als Link.

### Texte von einer KI schreiben lassen

Auf Wunsch schreibt eine KI aus den gesammelten Texten eine Beschreibung auf Deutsch und Englisch, für alle Spiele im gleichen Aufbau. Ein Admin trägt dafür im Browser unter **KI** den Anbieter (Claude, OpenAI, Gemini oder „Andere“), den API-Schlüssel und das Modell ein. Einen kostenlosen Schlüssel für Gemini gibt es unter [aistudio.google.com/apikey](https://aistudio.google.com/apikey).

Die KI schreibt nur für Spiele, deren [Zuordnung](#zuordnung) sicher ist oder die du selbst gewählt hast. Die Seite „KI“ zählt, wie viele deshalb fehlen. Passt der gefundene Text trotzdem, klicke beim Spiel auf **Von der KI neu schreiben**. Damit bestätigst du den Eintrag.

An den Anbieter gehen der Titel, die Edition und die Texte von Steam, GOG und Wikipedia, sonst nichts. Das läuft im Hintergrund, ein Spiel nach dem anderen. Jeder Text wird in einem zweiten Schritt gegen die Quellen geprüft und nachgebessert. Das verdoppelt die Anfragen mindestens, und Fehler sind trotzdem möglich. Du kannst jede Beschreibung selbst bearbeiten, dein Text gilt dann und wird nie überschrieben. Ist das Limit beim Anbieter erreicht, etwa das Tageslimit eines kostenlosen Zugangs, macht Archieve Pause und später von selbst weiter.

Der Schlüssel liegt nur in `/data/ai.json`, nicht in der Datenbank und damit nicht in den Sicherungen. Änderst du den Anbieter oder die Adresse, musst du ihn neu eingeben.

Unter „Andere“ trägst du jeden Dienst ein, der die Schnittstelle von OpenAI versteht, auch ein eigenes [Ollama](https://ollama.com) mit der Adresse `http://<host>:11434/v1/`. Es braucht dafür einen Kontext von mindestens 16.000 Tokens, stelle also bei Ollama `OLLAMA_CONTEXT_LENGTH=16384` oder mehr ein. Ohne Grafikkarte dauert ein Spiel lange.

## Nutzer einladen

Unter **Nutzer** erstellst du Einladungslinks für andere. Wer so dazukommt, ist kein Admin: Solche Konten sehen und laden alle Spiele, ändern können sie nur das eigene Passwort und die Sprache der Beschreibungen. Unter **Nutzer** kannst du jedes Konto zum Admin machen und ihm die Rechte wieder nehmen.

Die Oberfläche folgt der hellen oder dunklen Einstellung deines Systems.

## Einstellungen

| Variable | Bedeutung | Standard |
| --- | --- | --- |
| `ARCHIEVE_TRUSTED_PROXIES` | Adressen oder Netze deines Reverse Proxys, mit Komma getrennt | leer |
| `ARCHIEVE_STEAMGRIDDB_KEY` | Schlüssel für Cover von SteamGridDB | leer |
| `ARCHIEVE_BACKUPS` | Ordner für die Sicherungen der Datenbank | `/data/backups` |
| `ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE` | Erlaubte Anmeldeversuche pro Adresse und Minute | 10 |

**Zugriff von außen:** Nutze einen Reverse Proxy mit HTTPS oder ein VPN. Trage den Proxy in `ARCHIEVE_TRUSTED_PROXIES` ein. Sonst sieht Archieve alle Nutzer unter derselben Adresse, und sie teilen sich die Anmeldeversuche.

**Daten:** Alles liegt im Volume `archieve-data` unter `/data`. Willst du stattdessen einen eigenen Ordner einbinden, muss er dem Nutzer 1654 gehören, oder du setzt in der `compose.yaml` ein passendes `user:`.

## Sicherung

Die Angaben zu den Spielen stehen in den Spielordnern. Konten und Einladungen stehen nur in der Datenbank. Archieve sichert sie deshalb jeden Tag und behält die letzten sieben Stände. Am besten liegen sie auf einem anderen Laufwerk. Binde dafür einen Ordner in der `compose.override.yaml` ein, in den der Nutzer 1654 schreiben darf:

```yaml
      - /mnt/user/backup/archieve:/data/backups
```

Findet Archieve beim Start eine beschädigte oder gar keine Datenbank, nimmt es die neueste Sicherung und liest die Spielordner neu ein. Die beschädigte Datei bleibt als `archieve.db.damaged` liegen. Du musst dafür also nur neu starten. Die Sicherungen enthalten auch die Prüfwerte der Passwörter, gib sie nicht weiter.

Willst du ganz von vorn anfangen, lösche `archieve.db` und die Sicherungen. Nach dem neuen Einrichten liest Archieve alle Spiele wieder aus den Ordnern.

## Windows-Client

Der Client verbindet sich mit deinem Server und zeigt dieselbe Bibliothek wie der Browser. Bearbeiten und verwalten können Admins nur im Browser, also Ordner einlesen, Spiele bearbeiten und Nutzer verwalten. Auf der Seite eines Spiels kannst du es außerdem installieren, starten und wieder deinstallieren.

- **Installieren:** Beim ersten Mal wählst du einen Ordner für deine Spiele. Jedes Spiel bekommt darin einen eigenen Ordner mit seinem Titel. Gibt es den schon, heißt der neue `Titel (2)`, vorhandene Ordner bleiben unberührt. Bis ein Spiel fertig ist, liegt es im Unterordner `.archieve`. 7z und ZIP werden schon beim Laden entpackt, das Archiv wird nie gespeichert. Du brauchst also nur den Platz für das fertige Spiel, und Archieve prüft vorher, ob er frei ist. Spiele, die entpackt auf dem Server liegen, werden beim Senden komprimiert: Du lädst weniger, und auf dem Server entsteht keine zweite Kopie. Große 7z-Archive, die mit einem großen Wörterbuch gepackt sind, brauchen zum Entpacken ebenso viel freien Arbeitsspeicher, bis zu 4 GB. Kann dein Server (oder ein Proxy davor) keine Teile einer Datei schicken, wird das Archiv erst ganz geladen und braucht so lange zusätzlich Platz.
- **Unterbrochene Downloads** gehen mit **Fortsetzen** nahe der Stelle weiter, an der sie aufgehört haben, auch nach einem Neustart: bei 7z mitten im Archiv, bei ZIP ab der Datei, bei der sie waren. Manche Teile eines 7z-Archivs beginnen dabei von vorn.
- **Starten:** Welche Datei das Spiel startet, steht in der `game.nfo` oder Archieve findet sie am Namen. Ist das nicht eindeutig, fragt der Client dich einmal.
- **Deinstallieren** löscht den ganzen Ordner des Spiels, auch Spielstände, die darin liegen. Archieve löscht nur Ordner, die es selbst angelegt hat. Das erkennt es an der Datei `.archieve.json` darin.

Die Leiste links zeigt alle Spiele auf diesem Computer, auch laufende Downloads. Daraus startest du sie direkt, auch wenn der Server nicht erreichbar ist.

Installierte Spiele aktualisieren und Installer von GOG ausführen kann der Client noch nicht.

Den Installer baut GitHub: Öffne unter **Actions** den neuesten Lauf von **Client** und lade **Archieve-Windows** herunter. Er ist noch nicht signiert, deshalb warnt Windows beim ersten Start. Klicke dann auf **Weitere Informationen** und **Trotzdem ausführen**.

## Entwickeln

| Ordner | Inhalt |
| --- | --- |
| `server/` | API in C# mit ASP.NET Core und SQLite |
| `web/` | Oberfläche in Vue und TypeScript, für Browser und Client |
| `client/` | Desktop-Client mit Tauri und Rust |

```bash
cd server && ARCHIEVE_DATA=../data ARCHIEVE_GAMES=../games dotnet run --project Archieve.Server --urls http://localhost:8080
cd web && npm install && npm run dev
cd client && npx @tauri-apps/cli@2 dev
```

Tests: `dotnet test --solution Archieve.slnx` in `server/`, `npm run build` in `web/`, danach `cargo test` in `client/`.
Neue Migration: `dotnet tool restore && dotnet ef migrations add <Name> --project Archieve.Server -o Data/Migrations` in `server/`.
