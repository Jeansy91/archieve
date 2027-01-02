# Cover, Angaben und Zuordnung

Archieve sucht zu jedem Spiel ein Cover, Banner, Logo, Screenshots, Genre, Entwickler und Beschreibungen. Alles davon speichert es im Ordner des Spiels.

## Zuordnung

Archieve sucht zu jedem Spiel den passenden Eintrag bei Steam und GOG. Außerdem fragt es Wikidata, um Spiele zu finden, die dort anders heißen. Hast du [IGDB](#igdb) eingerichtet, hilft es bei Spielen, die danach noch unsicher sind. Alles, was aus dem Netz kommt, folgt diesem Eintrag, außer ein Admin [wählt Bilder von Hand](#bilder-von-hand-auswählen).

Bei einer großen Bibliothek kann die erste Zuordnung eine Stunde oder länger dauern, weil Steam und Wikidata die Zahl der Anfragen begrenzen. Sie läuft von selbst im Hintergrund weiter.

- **Sicher:** Name und Jahr passen.
- **Unsicher:** alles andere. Archieve zeigt dann vorläufig die beste Vermutung.

Admins finden unsichere Spiele unter **Verwaltung** > **Spiele** > **Nicht zugeordnet**. Stimmt die Vermutung, bestätigt **Stimmt** sie, sonst öffnet **Auswählen** die Seite zur Zuordnung. Bei jedem anderen Spiel öffnest du es in der **Verwaltung** und klickst auf seinem Reiter **Metadaten** unter **Zuordnung und Bilder** auf **Ändern**. Ein unsicheres Spiel bleibt außerhalb der Bibliothek.

### Welche Einträge sind dieses Spiel

Markiere alle richtigen Einträge, auch von mehreren Shops, höchstens fünf, zum Beispiel die von Steam und von GOG. Fehlt deiner, suche nach einem anderen Begriff oder füge die Adresse einer Seite bei Steam oder GOG ein. Ist [IGDB](#igdb) eingerichtet, werden seine Einträge auch bei jedem Spiel angeboten, und Adressen wie `https://www.igdb.com/games/...` gehen ebenfalls. Titel und Ordner des Spiels bleiben.

- Markierst du nichts, sucht Archieve für dieses Spiel nichts mehr. Es gilt als zugeordnet und lässt sich freigeben.
- **Automatisch suchen** gibt ein Spiel, über das du entschieden hast, wieder an Archieve.

### Was Archieve davon nimmt

- **Text:** Jeder markierte Eintrag zeigt seinen ganzen Text, du wählst den, der vorgeht. Er gibt auch Genre, Entwickler und Jahr vor, die anderen ergänzen ihn.
- **Cover, Banner, Logo und Gameplay-Bilder:** siehe [Bilder von Hand auswählen](#bilder-von-hand-auswählen). Ohne deine Wahl nimmt Archieve das Beste aus den markierten Einträgen.

**Übernehmen** speichert alles auf einmal. Übernimmst du eine unsichere Zuordnung, wie sie ist, ist sie damit bestätigt.

Deine Wahl ändert Archieve nie von selbst. Entfernst du einen Eintrag, entfernt es, was es von ihm geladen hat. Deine eigenen Texte und Bilder bleiben.

![Spiele ohne Zuordnung mit ihren Vorschlägen](../../screenshots/matching-light.webp)

## Bilder von Hand auswählen

Dieselbe Seite zeigt je Art, was die markierten Einträge und SteamGridDB anbieten. Du kannst beliebig mischen: je ein Cover, Banner und Logo und bis zu zwölf Gameplay-Bilder aus verschiedenen Einträgen, in deiner Reihenfolge. Der Filter zeigt nur eine Quelle, die Lupe zeigt ein Bild groß. **Archieve wählen lassen** überlässt eine Art wieder Archieve.

- Deine Wahl bleibt, wenn sich die Einträge ändern, solange der Eintrag markiert ist, aus dem sie stammt.
- Sie endet, wenn du die gewählte Datei aus dem Ordner löschst.
- [Eigene Bilder](#eigene-bilder) bleiben. Weiß Archieve nicht, ob ein Bild von dir ist, fragt es, bevor es das Bild ersetzt.

## Cover

Archieve nimmt das erste, das es findet:

1. das Cover im Ordner des Spiels
2. SteamGridDB, wenn du einen Schlüssel einträgst
3. Steam oder GOG, aus den Einträgen für die Bilder
4. [IGDB](#igdb), wenn das Spiel dort einen Eintrag hat
5. sonst eine Zeichnung

Banner und Logo folgen derselben Reihenfolge, aber ohne GOG, das keine hat, und ohne Zeichnung. Gameplay-Bilder kommen von Steam, GOG oder IGDB, weil SteamGridDB keine hat. Antwortet SteamGridDB nicht, nimmt Archieve die nächste Quelle. Bei Spielen aus der Zeit vor dieser Version werden Cover, Banner und Logo einmal getauscht, wenn ein Schlüssel eingetragen ist, auch wenn du ihn erst später einträgst. Das passiert nach und nach im Hintergrund. Eigene und selbst gewählte Bilder bleiben, ebenso alles, wofür SteamGridDB keinen Ersatz hat. Bilder aus dem Netz mit mehr als 10 MB verkleinert Archieve auf höchstens 3840 Pixel Breite oder Höhe.

SteamGridDB hat die größte Auswahl, auch für alte Spiele. Der Schlüssel ist kostenlos: Melde dich auf [steamgriddb.com](https://www.steamgriddb.com) an, erstelle ihn in den Einstellungen unter **API** und trage ihn in die `.env` ein:

```sh
ARCHIEVE_STEAMGRIDDB_KEY=dein-schluessel
```

Starte danach mit `docker compose up -d` neu.

Nach dem Hinzufügen vieler Spiele erscheinen die Cover nach und nach, weil Steam nur wenige Anfragen erlaubt. Für die Angaben braucht Archieve etwa eine Minute für zehn Spiele.

## IGDB

[IGDB](https://www.igdb.com) ist eine zusätzliche Quelle, wenn du willst. Ohne sie ändert sich nichts. Sie ist nur für nicht kommerzielle Nutzung kostenlos, und du brauchst eine kostenlose Anwendung bei Twitch:

1. Du brauchst ein Twitch-Konto mit Zwei-Faktor-Authentifizierung.
2. Registriere unter [dev.twitch.tv/console/apps](https://dev.twitch.tv/console/apps) eine Anwendung, mit `https://localhost` als **OAuth Redirect URL** und **Vertraulich** (Confidential) als Client-Typ.
3. Kopiere die **Client-ID** und erzeuge mit **New Secret** ein Geheimnis.
4. Öffne als Admin **Verwaltung** > **Quellen**, trage beides in der Karte **IGDB** ein und speichere. Archieve prüft den Zugang beim Speichern.

- Gleich danach werden alle unsicheren Spiele neu gesucht. Später fragt Archieve IGDB von selbst nur für Spiele, die nach Steam, GOG und Wikidata noch unsicher sind.
- IGDB führt auch zum richtigen Eintrag bei Steam oder GOG, wenn ein Spiel dort anders heißt.
- Sichere Zuordnungen und von dir gewählte Einträge ändern sich dadurch nie.
- Aus seinen Einträgen kommen ein englischer Text (kein deutscher), Genre, Entwickler, Jahr, Cover, Banner, Logo und Gameplay-Bilder. Von selbst nimmt Archieve sie nur aus dem IGDB-Eintrag eines Spiels.

Der Zugang liegt im Klartext in `/data/igdb.json`, lesbar nur auf dem Server. Er steht nicht in der Datenbank und nicht in ihren Sicherungen, und die Oberfläche zeigt ihn nie wieder an. Lehnt Twitch ihn später ab, ist IGDB aus, und die Seite **Quellen** sagt das. [Wünsche](wishes.md) nutzen IGDB nicht.

> [!NOTE]
> Die Verbindung zu IGDB ist bisher mit nachgestellten Antworten getestet. Melde dich bitte, wenn sie nicht funktioniert.

## Was im Ordner liegt

```
Kilometer Null [Gold Edition] (2021)/
  Screenshots/
    01.jpg
  banner.jpg
  cover.jpg
  game.nfo
  logo.png
  v2.7.7z
```

Bei einem Spiel, das nur aus einem Archiv besteht, liegt alles daneben: `Halbmast.nfo`, `Halbmast.jpg`, `Halbmast-banner.jpg`, `Halbmast-logo.png`, `Halbmast-screenshot-01.jpg`.

Der Ordner hat Vorrang vor der Datenbank. Du kannst alles von Hand ändern und die Ordner danach neu einlesen.

### Eigene Bilder

Lege ein Bild mit demselben Namen in den Ordner, als `.jpg`, `.png` oder `.webp` bis 10 MB. `folder.jpg` gilt auch als Cover. In `Screenshots` zählen die ersten zwölf nach Name. Deine Bilder ersetzt Archieve nicht, außer du stimmst beim Wählen anderer Einträge zu.

### game.nfo

Eine XML-Datei mit Titel, Edition, Jahr, Genre, Entwickler und Beschreibungen. Diese Elemente möchtest du vielleicht ändern:

| Element | Bedeutung |
|---|---|
| `title`, `edition`, `year`, `genre`, `developer` | wie auf der Seite gezeigt |
| `description`, `description_en` | deutscher und englischer Text in Markdown. Änderst du ihn, gilt er als dein eigener und wird nie überschrieben. |
| `source` | der Eintrag, zum Beispiel `<source match="manual">steam:400</source>`, bei IGDB `igdb:<Nummer>`. Mehrere sind möglich: Der erste geht vor und gibt Genre, Entwickler und Jahr vor, die anderen ergänzen Texte. |
| `picturesource` | freiwillig, Einträge für die Bilder, zum Beispiel `<picturesource>gog:9</picturesource>`, auch mehrere. Fehlt es oder ist es leer, folgen die Bilder den Texten. |
| `picked` | schreibt Archieve: [von Hand gewählte](#bilder-von-hand-auswählen) Arten von Bildern, zum Beispiel `<picked kind="cover">…</picked>` |
| `startfiles` | welche Dateien das Spiel starten, siehe unten |
| `hiddenversions` | Versionen, die [niemand angeboten bekommt](versions.md#welche-versionen-angeboten-werden) |
| `renamedversions` | frühere Namen von Versionen, die Archieve [umbenannt](versions.md#namen-korrigieren) hat |

Ein leeres Element heißt „gibt es nicht“. Fehlt ein Element, behält Archieve, was es weiß. Eigene Elemente bleiben erhalten. Liegt dort schon eine `game.nfo` eines anderen Programms, rührt Archieve sie nicht an.

### Welche Dateien das Spiel starten

Meist findet der Client die Datei am Namen, sonst fragt er einmal. Admins legen sie für alle fest, unter **Startdateien** auf dem Reiter **Versionen** des Spiels in der **Verwaltung**. Erst [dann erscheint ein Spiel](games-folder.md#vom-ordner-in-die-bibliothek) in der Bibliothek. Ein Spiel kann mehrere haben, zum Beispiel für eine Erweiterung oder einen Karteneditor.

Jeder Eintrag hat eine Datei und auf Wunsch einen Namen und Startparameter. Archieve schlägt die Programme vor, die es in der neuesten angebotenen Version findet. **Eintrag hinzufügen** legt einen an. **Speichern** speichert, und bei einem Spiel, das noch nicht in der Bibliothek ist, heißt der Knopf **Freigeben**. Der oberste Eintrag ist der Standard: **Spielen** startet ihn. Die anderen bietet der Client in einem Menü daneben an. Windows, Linux und Mac haben je eine eigene Liste.

In der `game.nfo` sieht das so aus:

```xml
<startfiles>
  <windows>Bin/Game.exe</windows>
  <windows name="Die Erweiterung" arguments="-window">Bin/Expansion.exe</windows>
  <windows name="Karteneditor">Tools/Editor.exe</windows>
</startfiles>
```

Der Pfad gilt ab dem Ordner des installierten Spiels. `linux` und `mac` gehen genauso.

## Beschreibungen

Archieve sammelt deutsche und englische Texte von Steam und GOG, dazu englische von [IGDB](#igdb), soweit sie zu den Einträgen gehören, und zeigt den ersten davon aufgeräumt an. Jeder Nutzer wählt eine [Sprache](../user/account.md#sprache-der-beschreibungen).

Mit **Beschreibung bearbeiten** auf dem Reiter **Metadaten** schreiben Admins einen eigenen Text in Markdown. Der gefundene bleibt gespeichert und lässt sich jederzeit zurückholen. Eine [KI](ai-texts.md) kann aus den Quellen einheitliche Texte schreiben.

### Update von einer Version mit Wikipedia

Wikipedia ist keine Quelle mehr. Für deine vorhandenen Spiele heißt das:

- Einträge von Wikipedia und Wikidata fallen weg. Hat ein Spiel danach keinen Eintrag mehr, sucht Archieve neu. Findet es nichts Sicheres, fehlt das Spiel in der Bibliothek, bis du es unter **Nicht zugeordnet** zuordnest oder ohne Eintrag bestätigst.
- Direkt aus Wikipedia übernommene Texte verschwinden oder werden durch Texte der Shops ersetzt.
- Deine eigenen Texte und Texte der KI bleiben. Ein Text der KI, der Wikipedia genutzt hat, behält den Link zum Artikel, bis er neu geschrieben wird.

## Edition

Das Feld **Edition** auf dem Reiter **Metadaten** setzt, ändert oder entfernt die Edition.
