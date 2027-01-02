# Archieve

Selbstgehostete Spielebibliothek: Server im Docker-Container, Web-Oberfläche, später ein Windows-Client (Tauri).

- Texte in der Oberfläche und Fehlermeldungen der API sind deutsch (Du-Form). Code, Bezeichner und Kommentare sind englisch.
- Fehler, die Nutzer sehen sollen, kommen über `Api/Problems.cs`. Die Oberfläche zeigt deren Text unverändert.
- Der Code von Drop und RomM steht unter AGPL-3.0: nichts daraus übernehmen. Aus LANCommander (MIT) darf übernommen werden, mit Lizenzhinweis.
- Stil „Falz“: flache Flächen in den Logofarben, um 8 Grad geneigt, Text darauf aufrecht. Ausnahme: Cover in der Bibliothek und in den Suchergebnissen stehen gerade und vollständig da, ohne Neigung. Schrift Archivo, Überschriften breit. Keine Verläufe, Schatten oder runden Ecken. Farben nur über die Variablen in `web/src/style.css`, immer hell und dunkel. Akkordeons nutzen die Klasse `accordion`: Pfeil auf eigener geneigter Fläche, offen auf `--surface`.
- Statustexte (leer, lädt, Fehler, gespeichert) nie als bloßer Absatz, sondern über `web/src/StatusNote.vue`.
- Angaben und Bilder eines Spiels gehören in dessen Ordner (`Library/GameNfo.cs`, `Library/GameMedia.cs`), die Datenbank ist dafür nur der Cache. Änderungen daran laufen über `GameMedia.UpdateAsync`. Inhalt von Spieldateien, fremde NFO-Dateien und eigene Bilder der Nutzer nie ändern. Spieldateien nur auf Klick eines Admins umbenennen oder umwandeln, Originale dabei aufheben (`Library/StorageRenamer.cs`, `Library/StorageConverter.cs`).
- Neue Endpunkte brauchen einen Test in `server/Archieve.Server.Tests` (echter Server, eigene leere Datenbank).
- Befehle zum Bauen und Testen stehen in der `CONTRIBUTING.md`.
- Das Repository ist öffentlich. Website und Wiki entstehen aus `docs/`, Englisch und Deutsch immer zusammen ändern. Bilder nur mit erfundenen Spielen.
