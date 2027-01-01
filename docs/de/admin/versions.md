# Versionen und Updates

Im Ordner eines Spiels können mehrere Versionen liegen, jede als 7z, als ZIP oder entpackt in einem Unterordner. Der Name sagt Archieve, was es ist:

| Name | Bedeutung |
|---|---|
| `v1.2.7z` | vollständige Version 1.2 |
| `v1.1-to-v1.2.7z` | Update mit nur den Änderungen von 1.1 zu 1.2 |
| `v1.2-linux.7z` | Version für Linux |
| `v1.2-mac.7z` | Version für macOS |

Ohne System im Namen gilt Windows. Dieselben Namen gelten für `.zip` und für Ordner.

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

## Was nicht zum Spiel gehört

Unterordner wie `Installer` oder `Nordlicht - Soundtrack` lässt Archieve aus. Lege Soundtracks und Handbücher unter [`Extras`](extras.md) ab, dann lassen sie sich in Archieve öffnen.

> [!NOTE]
> Der Client installiert die Version, die du wählst, und [aktualisiert installierte Spiele](../user/windows-client.md#ein-spiel-aktualisieren) auf Wunsch auf die neueste.
