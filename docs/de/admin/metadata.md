# Cover, Angaben und Zuordnung

Archieve sucht zu jedem Spiel ein Cover, Banner, Logo, Screenshots, Genre, Entwickler und Beschreibungen. Alles davon speichert es im Ordner des Spiels.

## Zuordnung

Archieve sucht zu jedem Spiel den passenden Eintrag bei Steam und GOG und, wenn kein Shop es hat, bei Wikidata. Alles, was aus dem Netz kommt, folgt diesem Eintrag, außer ein Admin [wählt Texte und Bilder getrennt](#texte-und-bilder-getrennt).

Bei einer großen Bibliothek kann die erste Zuordnung eine Stunde oder länger dauern, weil Steam und Wikidata die Zahl der Anfragen begrenzen. Sie läuft von selbst im Hintergrund weiter.

- **Sicher:** Name und Jahr passen.
- **Unsicher:** alles andere. Archieve zeigt dann vorläufig die beste Vermutung.

Admins finden unsichere Spiele in der oberen Leiste unter **Zuordnung**. Auf der Seite jedes Spiels geht dasselbe mit **Zuordnung ändern**. Zur Wahl stehen:

- einer der Vorschläge
- ein Treffer der Suche (den Suchbegriff kannst du dabei ändern, Titel und Ordner des Spiels bleiben)
- die Adresse einer Seite bei Steam, GOG, Wikipedia oder Wikidata
- **kein Eintrag**: Dann sucht Archieve für dieses Spiel nichts

Jeder Vorschlag zeigt, was er mitbringt: den Anfang des Textes und mit **Vorschau** den ganzen Text und die Bilder. Bei zugeordneten und passenden Einträgen lädt das von selbst, bei den anderen, wenn du auf **Vorschau** drückst.

Deine Wahl ändert Archieve nie von selbst. Wählst du einen anderen Eintrag, entfernt es, was es für den alten geladen hat. Deine eigenen Texte und Bilder bleiben.

### Texte und Bilder getrennt

**Wählen** nimmt einen Eintrag für alles. Mit **Texte und Bilder getrennt wählen** bestimmst du, aus welchen Einträgen die **Texte** und aus welchen die **Bilder** kommen, und dann **Übernehmen**.

- Für beides sind bis zu fünf Einträge möglich, die sich ergänzen, zum Beispiel Texte von Steam und GOG, Bilder von GOG.
- Der zuerst gewählte Eintrag geht vor. Bei den Texten gibt er auch Genre, Entwickler und Jahr vor.
- Wikipedia liefert nur Texte.
- Wählst du für die Bilder keinen Eintrag, folgen sie den Texten.

Änderst du nur die Bilder, bleiben die Texte, auch ein Text der KI. Änderst du nur die Texte, bleiben die Bilder, außer sie folgen den Texten.

![Unsichere Spiele mit ihren Vorschlägen](../../screenshots/matching-light.webp)

## Bilder von Hand auswählen

**Bilder auswählen** auf der Seite des Spiels zeigt, was es für Cover, Banner, Logo und Gameplay-Bilder gibt, aus allen Einträgen des Spiels und von SteamGridDB. Du wählst je ein Cover, Banner und Logo und bis zu zwölf Gameplay-Bilder in der Reihenfolge, in der du sie anklickst. **Automatisch** überlässt die Wahl wieder Archieve.

- Deine Wahl bleibt, wenn sich die Einträge für die Bilder ändern.
- Sie endet, wenn du für alles einen anderen Eintrag wählst oder die gewählte Datei aus dem Ordner löschst.
- [Eigene Bilder](#eigene-bilder) bleiben. Weiß Archieve nicht, ob ein Bild von dir ist, fragt es, bevor es das Bild ersetzt.

## Cover

Archieve nimmt das erste, das es findet:

1. das Cover im Ordner des Spiels
2. SteamGridDB, wenn du einen Schlüssel einträgst
3. Steam oder GOG, aus den Einträgen für die Bilder
4. sonst eine Zeichnung

SteamGridDB hat die größte Auswahl, auch für alte Spiele. Der Schlüssel ist kostenlos: Melde dich auf [steamgriddb.com](https://www.steamgriddb.com) an, erstelle ihn in den Einstellungen unter **API** und trage ihn in die `.env` ein:

```sh
ARCHIEVE_STEAMGRIDDB_KEY=dein-schluessel
```

Starte danach mit `docker compose up -d` neu.

Nach dem Hinzufügen vieler Spiele erscheinen die Cover nach und nach, weil Steam nur wenige Anfragen erlaubt. Für die Angaben braucht Archieve etwa eine Minute für zehn Spiele.

## Was im Ordner liegt

```
Kilometer Null [Gold Edition] (2021)/
  v2.7.7z
  game.nfo
  cover.jpg
  banner.jpg
  logo.png
  Screenshots/
    01.jpg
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
| `source` | der Eintrag, zum Beispiel `<source match="manual">steam:400</source>`. Mehrere sind möglich: Der erste geht vor und gibt Genre, Entwickler und Jahr vor, die anderen ergänzen Texte. |
| `picturesource` | freiwillig, Einträge für die Bilder, zum Beispiel `<picturesource>gog:9</picturesource>`, auch mehrere. Fehlt es oder ist es leer, folgen die Bilder den Texten. |
| `picked` | schreibt Archieve: [von Hand gewählte](#bilder-von-hand-auswählen) Arten von Bildern, zum Beispiel `<picked kind="cover">…</picked>` |
| `startfiles` | welche Dateien das Spiel starten, siehe unten |

Ein leeres Element heißt „gibt es nicht“. Fehlt ein Element, behält Archieve, was es weiß. Eigene Elemente bleiben erhalten. Liegt dort schon eine `game.nfo` eines anderen Programms, rührt Archieve sie nicht an.

### Welche Dateien das Spiel starten

Meist findet der Client die Datei am Namen, sonst fragt er einmal. Mit **Startdateien** auf der Seite des Spiels legen Admins sie für alle fest. Ein Spiel kann mehrere haben, zum Beispiel für eine Erweiterung oder einen Karteneditor.

Jeder Eintrag hat eine Datei und auf Wunsch einen Namen und Startparameter. Archieve schlägt die Programme vor, die es in der neuesten Version findet. Der oberste Eintrag ist der Standard: **Spielen** startet ihn. Die anderen bietet der Client in einem Menü daneben an. Windows, Linux und Mac haben je eine eigene Liste.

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

Archieve sammelt deutsche und englische Texte von Steam, GOG und Wikipedia, soweit sie zu den Einträgen gehören, und zeigt den ersten davon aufgeräumt an. Jeder Nutzer wählt eine [Sprache](../user/account.md#sprache-der-beschreibungen).

Mit **Beschreibung bearbeiten** schreiben Admins einen eigenen Text in Markdown. Der gefundene bleibt gespeichert und lässt sich jederzeit zurückholen. Eine [KI](ai-texts.md) kann aus den Quellen einheitliche Texte schreiben.

## Edition

**Edition angeben** auf der Seite des Spiels setzt, ändert oder entfernt die Edition.
