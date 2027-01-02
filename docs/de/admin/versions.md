# Versionen und Updates

Im Ordner eines Spiels können mehrere Versionen liegen, jede als 7z, als ZIP oder entpackt in einem Unterordner. Der Name sagt Archieve, was es ist:

| Name | Bedeutung |
|---|---|
| `v1.2.7z` | vollständige Version 1.2 |
| `v1.1-to-v1.2.7z` | Update mit nur den Änderungen von 1.1 zu 1.2 |
| `v1.2-linux.7z` | Version für Linux |
| `v1.2-mac.7z` | Version für macOS |

Ohne System im Namen gilt Windows. Dieselben Namen gelten für `.zip` und für Ordner.

Zur [Prüfung](#regeln-und-prüfung) passt ein Name, wenn die Version eine Ziffer und weder Leerzeichen noch `_` hat. Vor eine bloße Zahl gehört ein `v`: `v1.4.7z` statt `1.4.7z`. Namen wie `b25839` oder `update-7` sind in Ordnung.

```
Nordlicht (2019)/
  v1.0.7z
  v1.0-to-v1.1.7z
  v1.1-to-v1.2.7z
  v1.2-linux.7z
```

Version 1.2 für Windows besteht hier aus der vollständigen Version 1.0 und zwei Updates. Der Client lädt alle drei und spielt sie der Reihe nach ein.

## Was in ein Update gehört

Ein Update enthält ganze Dateien: alles, was seit der Version davor neu ist oder sich geändert hat, in denselben Ordnern wie im Spiel. Jedes Update muss lückenlos an das vorige anschließen, sonst lädt der Client die vollständige Version.

Hat die neue Version manche Dateien nicht mehr, lege ganz oben in das Update eine Textdatei mit dem Namen `.archieve-deleted.txt`, mit einer Datei pro Zeile:

```
data/old-level.pak
bin/helper.dll
```

Sie ist ein UTF-8-Text mit Pfaden ab dem Ordner des Spiels. Nenne nur Dateien, keine Ordner, Platzhalter oder Kommentare. Leere Ordner verschwinden von selbst. Ist eine Zeile ungültig, spielt der Client das Update nicht ein. Vollständige Versionen brauchen keine solche Liste.

## Reihenfolge

Archieve sortiert nach der Nummer, `v1.10` ist also neuer als `v1.9`. Passen die Nummern nicht zusammen, etwa `b7` und `v2.1`, gilt die Version als neu, zu der die Updates führen, sonst die mit dem jüngsten Dateidatum.

Admins können die Reihenfolge selbst festlegen: Öffne in der **Verwaltung** das Spiel und seinen Reiter **Versionen**, dann ziehe die Versionen oder nimm die Pfeile. **Automatisch sortieren** überlässt die Reihenfolge wieder Archieve. Versionen ohne Nummer lassen sich nicht verschieben.

## Welche Versionen angeboten werden

In derselben Liste hat jede Version je System ein Häkchen. Nimm es weg, und niemand bekommt sie mehr angeboten. Die neueste ist dann die erste angebotene. Ein Spiel ohne angebotene Version verlässt die Bibliothek.

Die Dateien bleiben. Archieve merkt sich die Wahl in der `game.nfo` des Spiels:

```xml
<hiddenversions>
  <version system="windows">v1.3</version>
</hiddenversions>
```

![Versionen eines Spiels in der Verwaltung](../../screenshots/edit-versions-light.webp)

## Regeln und Prüfung

Unter **Verwaltung** > **Spieldateien** legst du fest, wie Versionen liegen sollen, und siehst, was davon abweicht. Ohne deinen Klick passiert nichts. Erst dann [benennt Archieve um](#namen-korrigieren), [macht aus vollständigen Versionen Updates](#vollständige-versionen-in-updates-umwandeln) oder [ändert das Format](#format-ändern). Beim Umwandeln hebt es die Originale auf.

Die Regeln, unter **Regeln**:

| Regel | Auswahl | Am Anfang |
|---|---|---|
| **Versionen liegen als** | 7z, ZIP, **Entpackt** oder **Egal** | Egal |
| **Updates immer inkrementell** | Ja oder Nein. Bei Ja bleibt die älteste Version vollständig, und jede neuere soll ein Update sein. | Nein |
| **Nur wenn es mindestens spart** | 10, 30 oder 50 %. Darunter ist eine vollständige Version keine Abweichung. | 30 % |
| **Namen der Spieleordner** | `Titel [Edition] (Jahr)`, `Titel (Jahr)`, `Titel`, ein eigenes Muster oder **Egal** (wird nicht geprüft) | `Titel [Edition] (Jahr)` |

Ein eigenes Muster nutzt die Platzhalter `{Titel}`, `{Edition}` und `{Jahr}`. `{Titel}` muss einmal vorkommen, die anderen höchstens einmal. Edition und Jahr fallen samt ihren Klammern weg, wenn ein Spiel keine hat. Zeichen, die Windows nicht erlaubt, ersetzt Archieve: Aus „Halde 9: Nachtschicht“ wird `Halde 9 - Nachtschicht`. Das Muster darf bis zu 100 Zeichen haben, keines von `/ \ : * ? " < > |`, und nicht mit `.` oder `_` beginnen oder mit `.` oder einem Leerzeichen enden.

**Prüfung** zeigt, was abweicht: Spieleordner, die nicht zum Muster passen, Namen von Versionen, die nicht passen (siehe oben), vollständige Versionen, die Updates sein könnten, und Versionen in einem anderen Format. Archieve prüft nach dem Einlesen der Ordner, nach einer Änderung der Regeln und wenn du auf **Neu prüfen** klickst. Solange die Namen der Versionen nicht passen, sucht es bei diesem Spiel nicht nach möglichen Updates, weil die Reihenfolge dann nicht sicher ist.

**Nur zur Info** listet, was keine Abweichung ist, etwa ein Update, dessen Ausgangsversion fehlt, oder eine Version, die als Update kaum kleiner wäre.

### Namen korrigieren

**Umbenennen** gibt einem Spieleordner oder allen unpassenden Versionen eines Spiels den Namen, der daneben steht. **Alle … umbenennen** macht das für alle Spiele. Solange du auf der Seite bleibst, holt **Rückgängig** die alten Namen zurück.

- Überschrieben wird nichts. Gibt es den neuen Namen schon oder kann Archieve aus dem alten keine Version lesen, fehlt der Knopf: Benenne dann selbst um.
- Deine Reihenfolge der Versionen und die ausgeblendeten bleiben. Die alten Namen der Versionen merkt sich Archieve in der `game.nfo`, damit installierten Spielen nicht dieselbe Version als Update angeboten wird. Dafür muss der Client so neu sein wie der Server.
- Laufende Downloads dieser Versionen beginnen von vorn.
- Für Spieleordner muss der Nutzer 1654 auch im obersten Ordner mit den Spielen schreiben dürfen, siehe [Schreibrecht](games-folder.md#schreibrecht).

### Vollständige Versionen in Updates umwandeln

Steht **Updates immer inkrementell** auf Ja, baut **Umwandeln** aus einer vollständigen Version ein Update, das nur die Änderungen enthält, zum Beispiel `v1.1-to-v1.2.7z` aus `v1.2.7z`. Das geht mit 7z, ZIP und entpackten Versionen. Das Update bekommt gleich das Format aus deinen Regeln.

Die Arbeit läuft im Hintergrund, eine Version nach der anderen, und kann bei großen Spielen Stunden dauern. Die Seite kannst du schließen. Nach einem Neustart des Servers beginnt ein Auftrag von vorn. Unter **Aufträge** siehst du den Fortschritt und kannst abbrechen.

1. Archieve vergleicht den Inhalt aller Dateien, packt die geänderten und listet die gelöschten auf.
2. Es liest das neue Update zurück. Zusammen mit der Version davor muss es genau die Dateien der vollständigen Version ergeben. Stimmt das nicht oder spart es weniger, als deine Regel verlangt, bleibt alles, wie es war.
3. Lädt gerade jemand die Version herunter, wartet Archieve. Dann tritt das Update an ihre Stelle, und das Original wandert nach `.archieve/originals` im Ordner des Spiels.

**Originale** listet, was aufgehoben wurde. **Zurückholen** stellt die vollständige Version wieder her und entfernt das Update. **Löschen** ist endgültig, und erst dann gewinnst du den Platz.

Bis dahin braucht das Update zusätzlichen Platz, und während es entsteht, auch Platz für die geänderten Dateien, entpackt und gepackt. Archieve prüft das vorher.

### Format ändern

Liegt eine Version oder ein Update in einem anderen Format, als unter **Versionen liegen als** steht, packt **Umwandeln** neu oder entpackt, zum Beispiel `v1.2.zip` zu `v1.2.7z`. Es läuft genauso ab: im Hintergrund, mit Prüfung, dass jede Datei gleich geblieben ist, und das Original bleibt unter **Originale**. Für Clients ist es dieselbe Version, installierten Spielen wird also kein Update angeboten.

- Passt der Name nicht zum Schema, benenne die Version zuerst um.
- Liegt das Spiel direkt in seinem Ordner, verschiebe die Dateien zuerst selbst in einen Unterordner wie `v1.0`.
- Archive mit leeren Ordnern entpackt Archieve nicht, weil diese Ordner beim Installieren sonst fehlen würden.
- Beim Umpacken von einem Archiv in ein anderes braucht Archieve Platz für das entpackte Spiel und das neue Archiv.

### Einstellungen für 7z

Unter **Regeln** > **7z packen** stellst du ein, was du aus 7-Zip kennst: Stärke, Wörterbuch, Wortgröße, solide Blöcke und Threads. Das Verfahren ist LZMA2.

Ein großes Wörterbuch macht Archive kleiner, braucht aber Arbeitsspeicher: zum Packen etwa das Zehnfache des Wörterbuchs, ab 4 Threads ein Mehrfaches davon. Zum Entpacken braucht jeder PC bis zur Größe des Wörterbuchs. 7-Zip verkleinert das Wörterbuch auf die Größe des Inhalts, kleine Updates brauchen also weniger. Die Seite zeigt beide Werte, und Archieve fängt nicht an, wenn der Speicher des Servers oder Containers nicht reicht. Um vorhandene Archive umzuwandeln, braucht auch der Server so viel Speicher, wie deren Wörterbuch groß ist.

Größen mit **etwa** sind geschätzt. Archieve liest sie aus den Dateilisten der Archive, ohne sie zu entpacken.

## Was nicht zum Spiel gehört

Unterordner wie `Installer` oder `Nordlicht - Soundtrack` lässt Archieve aus. Lege Soundtracks und Handbücher unter [`Extras`](extras.md) ab, dann lassen sie sich in Archieve öffnen.

> [!NOTE]
> Der Client installiert die Version, die du wählst, und [aktualisiert installierte Spiele](../user/windows-client.md#ein-spiel-aktualisieren) auf Wunsch auf die neueste.
