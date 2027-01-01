# Admin-Handbuch

Dieses Handbuch ist für alle, die einen Archieve-Server betreiben. Es erklärt, wie du ihn installierst, deine Spiele hinzufügst, andere einlädst und alles am Laufen hältst. Wie man die Bibliothek und den Windows-Client benutzt, steht im [Benutzerhandbuch](../user/index.md).

Archieve ist ein einzelner Docker-Container mit einer eigenen kleinen Datenbank. Deine Spiele bleiben in deinen Ordnern, und was Archieve über ein Spiel weiß, liegt direkt daneben.

## Einrichten

1. [Installation](installation.md): Docker Compose, der Spieleordner und der erste Start.
2. [Spieleordner](games-folder.md): wie du Ordner benennst, mehrere Ordner, Schreibrecht.
3. [Nutzer und Einladungen](users.md): Konten für Familie und Freunde.
4. [Reverse Proxy und HTTPS](reverse-proxy.md): für den Zugriff von außen.

## Verwaltung

Alles, was Admins tun, hat einen eigenen Bereich: Klicke in der oberen Leiste auf **Verwaltung**, am Handy unter **Menü**. Es gibt ihn nur im Browser.

| | |
|---|---|
| **Übersicht** | was auf dich wartet, und die Ordner einlesen |
| **Spiele** | Spiele, die **Nicht zugeordnet**, **Ohne Installation** oder **In der Bibliothek** sind, jedes mit einer Seite für **Metadaten** und **Versionen** |
| **Wünsche** | über [Wünsche](wishes.md) entscheiden |
| **Nutzer** | [Konten und Einladungen](users.md) |
| **KI** | [Beschreibungen von einer KI](ai-texts.md) |

Die Bibliothek selbst zeigt nur [Spiele, die sich installieren lassen](games-folder.md#vom-ordner-in-die-bibliothek).

## Deine Bibliothek

- [Versionen und Updates](versions.md): mehrere Versionen eines Spiels, Updates, Linux und macOS.
- [Extras](extras.md): Soundtracks, Handbücher, Artbooks.
- [Cover, Angaben und Zuordnung](metadata.md): woher Bilder und Texte kommen und wie du sie korrigierst.
- [Beschreibungen von einer KI](ai-texts.md): auf Wunsch.
- [Wünsche](wishes.md): Spiele, die deinen Nutzern fehlen.

## Betreiben

- [Konfiguration](configuration.md): alle Einstellungen.
- [Sicherung und Updates](backup-and-updates.md)
- [Datenschutz und Sicherheit](privacy.md): was gespeichert wird und was deinen Server verlässt.
- [Fehlerbehebung](troubleshooting.md)

## Was heute geht

| | |
|---|---|
| **Fertig** | Bibliothek im Browser, Verwaltung, Konten, Cover und Beschreibungen, Extras mit Player und Betrachter, Versionen und Updates auf dem Server |
| **Früh** | Der Windows-Client: Spiele installieren, aktualisieren, starten und entfernen. Bisher ist er vor allem unter Linux getestet. |
| **Geplant** | GOG-Installer ausführen, Abhängigkeiten wie Visual C++ und DirectX, ältere Konsolen im Browser, Verbindung mit einem GOG-Konto. Nichts davon gibt es schon. |
