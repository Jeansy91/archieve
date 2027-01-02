# Windows-Client

Der Client zeigt dieselbe Bibliothek wie der Browser und kann Spiele außerdem installieren, aktualisieren, starten und entfernen.

> [!NOTE]
> Der Client ist eine frühe Version. Getestet wurde bisher vor allem unter Linux. [Melde](https://github.com/Jeansy91/archieve/issues/new/choose) bitte, was auf deinem Windows-PC nicht klappt.

![Ein Spiel im Client, links die installierten Spiele](../../screenshots/client-game-light.webp)

## Installieren

1. Öffne deinen Server im Browser, melde dich an und klicke oben auf **Client**, dann auf **Client für Windows herunterladen**. Fragt der Browser nach, behalte die Datei.
2. Starte sie. Sie ist nicht signiert, deshalb warnt Windows: Klicke auf **Weitere Informationen** und **Trotzdem ausführen**.
3. Gib die Adresse deines Servers ein und melde dich an. Sie steht auf der Seite mit dem Download zum Kopieren.

Du bekommst den Client, der zur Version deines Servers gehört. Hat der Server keinen, etwa weil sein Image selbst gebaut ist, führt der Knopf zur [neuesten Version](https://github.com/Jeansy91/archieve/releases/latest) auf GitHub: Nimm dort die Datei mit der Endung `-setup.exe`. Dort steht auch ihre SHA-256-Prüfsumme.

Über deinen Namen oben meldest du dich ab oder öffnest die Einstellungen für [dein Konto](account.md).

## Starten, schließen und beenden

- Unter **Einstellungen** oben im Client steht der Schalter **Mit Windows starten**. Archieve startet dann ohne Fenster und wartet neben der Uhr.
- Wenn du das Fenster schließt, wird Archieve nicht beendet. Es bleibt neben der Uhr, und Installationen laufen weiter. Ein Klick auf das Symbol öffnet es wieder.
- Zum Beenden klickst du mit der rechten Maustaste auf das Symbol und wählst **Beenden**. Unter Windows 11 steckt das Symbol manchmal hinter dem kleinen Pfeil neben der Uhr.

## Neue Versionen des Clients

Der Client hält sich selbst aktuell. Er fragt deinen Server regelmäßig, ob der einen neueren Client hat, lädt ihn im Hintergrund und spielt ihn ein, wenn es niemanden stört:

- wenn du Archieve beendest,
- beim nächsten Start, falls es vorher nicht ging,
- während Archieve [neben der Uhr wartet](#starten-schließen-und-beenden) und weder ein Spiel noch Musik läuft und nichts installiert wird.

Solange das Fenster offen ist, startet nichts von selbst neu. Unter **Einstellungen** oben im Client steht die Version, und **Jetzt neu starten** spielt eine neue sofort ein. Deine Spiele und Einstellungen bleiben.

Der Client folgt immer deinem Server: Wird der Server aktualisiert, ziehen die Clients nach. Auf eine ältere Version geht er nie zurück, auch wenn der Server das tut. Jedes Update ist signiert, und der Client lehnt Dateien ab, die nicht von Archieve stammen, auch wenn sie von deinem Server kommen.

Version 0.1.0 kann das noch nicht. Lade den Client dafür noch einmal von deinem Server herunter und installiere ihn über den alten. Ein selbst gebauter Client aktualisiert sich nicht.

## Ein Spiel installieren

Öffne seine Seite und klicke auf **Installieren**. Es öffnet sich ein Fenster mit der Version und dem Ordner, in den das Spiel kommt, samt freiem Platz. Gibt es mehrere Versionen oder Ordner, wählst du sie dort aus. **Installieren** in diesem Fenster startet den Download, **Abbrechen** schließt es.

Darunter wählst du, ob das Spiel [Verknüpfungen](#verknüpfungen) bekommt.

Beim ersten Mal zeigt das Fenster bei **Installieren in** deine Laufwerke. Wähle eines aus: Archieve schlägt darauf einen Ordner vor, über **Ändern** nimmst du einen anderen auf demselben Laufwerk. **Installieren** fügt das Laufwerk hinzu und startet den Download. Jedes Spiel bekommt darin einen eigenen Ordner mit seinem Titel. Ordner, die schon da sind, bleiben unberührt.

Spiele werden nacheinander installiert.

Du kannst das auch [im Browser oder am Handy](install-from-web.md) starten.

Admins sehen auf der Seite eines Spiels oben rechts außerdem **Im Web bearbeiten**. Das öffnet das Spiel in der **Verwaltung** im Browser. Beim ersten Mal meldest du dich dort an, danach kommst du direkt zum Spiel.

**Platz:** 7z- und ZIP-Archive werden schon beim Laden entpackt, du brauchst also nur den Platz für das fertige Spiel. Der Client prüft vorher, ob er da ist.

**Arbeitsspeicher:** Große 7z-Archive können zum Entpacken bis zu 4 GB freien Arbeitsspeicher brauchen.

## Installationsordner

Unter **Einstellungen** oben im Client stehen bei **Speicherplatz** deine Ordner für Spiele, einer pro Laufwerk, mit seinem freien Platz. Ein Klick klappt ihn auf.

- Du brauchst mindestens ein Laufwerk. **Laufwerk hinzufügen** trägt ein weiteres ein. Wie in Steam werden nur Laufwerke angeboten, die noch keinen Ordner haben, so hat jedes höchstens einen.
- Archieve schlägt einen Ordner auf dem Laufwerk vor, über **Ändern** nimmst du dort einen anderen. Fehlt eine Festplatte, schließe sie an und klicke auf **Neu suchen**. Ein Netzlaufwerk erscheint, sobald es in Windows verbunden ist.
- Neue Spiele landen im Ordner mit der Markierung **Standard**. Mit **Als Standard** wird es ein anderer.
- Hast du mehrere Ordner, kannst du im Fenster zum Installieren bei **Installieren in** einen auswählen.
- **Ändern** wählt statt eines Ordners einen anderen auf demselben Laufwerk, **Entfernen** nimmt ihn aus der Liste. Beides verschiebt und löscht keine Dateien: Dort installierte Spiele bleiben in ihrem Ordner und funktionieren weiter.

Auch **Ordner verwalten** in diesem Fenster führt dorthin.

### Was den Platz belegt

Ein aufgeklappter Ordner zeigt mit einem Balken, wie viel des Laufwerks deine Spiele belegen (**Spiele**), wie viel alles andere belegt (**Anderes**) und wie viel frei ist (**Frei**). Darunter stehen die Spiele im Ordner mit ihrer Größe und wann du sie zuletzt gespielt hast, sortiert nach Größe, **Zuletzt gespielt** oder Name. Bei großen Spielen dauert die Größe einen Moment.

Um Platz zu schaffen, hakst du Spiele an und klickst unter der Liste auf **Deinstallieren**. Sie werden nacheinander entfernt, siehe [Ein Spiel entfernen](#ein-spiel-entfernen). Spiele, die gerade laufen, installiert, aktualisiert oder verschoben werden, lassen sich nicht anhaken.

Um Spiele wie in Steam auf ein anderes Laufwerk zu verschieben, hakst du sie an und klickst auf **Verschieben**. Wähle den Ordner, in den sie sollen. Ein Laufwerk mit zu wenig Platz oder eines, das nicht erreichbar ist, lässt sich nicht wählen. Hast du nur ein Laufwerk, fügst du über **Laufwerk hinzufügen** zuerst ein zweites hinzu.

Die Spiele werden nacheinander verschoben, den Client kannst du währenddessen weiter benutzen. Die Liste, die Leiste links und die Seite des Spiels zeigen, wie weit es ist. Während ein Spiel verschoben wird, kannst du es nicht spielen, aktualisieren oder deinstallieren. Eines, das noch wartet, lässt sich spielen. **Abbrechen** bricht das Verschieben ab.

Das Original wird erst gelöscht, wenn alles kopiert ist. Geht etwas schief, oder wird der Client oder der Computer mittendrin beendet, liegt das Spiel noch in seinem alten Ordner. Die Liste zeigt dann, was passiert ist: **Nochmal** versucht es erneut, **Verwerfen** entfernt die Meldung.

Liegen noch Spiele in einem Ordner, den du geändert oder entfernt hast, stehen sie unter diesem Ordner mit der Markierung **Nicht mehr in der Liste**.

## Downloads begrenzen und pausieren

Unter **Einstellungen** oben im Client regelt **Downloads**, wie viel Archieve von deiner Leitung nimmt:

- **Höchstgeschwindigkeit in MB/s** gilt für alle Downloads zusammen: Spiele, Updates, neue Versionen des Clients und Dateien, die du speicherst. Ein leeres Feld heißt unbegrenzt. Internetanschlüsse werden meist in Mbit/s angegeben, 1 MB/s sind 8 Mbit/s.
- **Keine Downloads, während Spiele laufen** ist von Anfang an eingeschaltet. Startest du ein Spiel mit Archieve, pausieren die Downloads und gehen danach von selbst weiter. Das gilt auch für [Installationen aus dem Web](install-from-web.md). Nur Dateien, die du selbst speicherst, etwa ein Handbuch, lädt der Client trotzdem.

Spiele, die du nicht mit Archieve startest, bemerkt der Client nicht. Auch wenn ein Spiel nur einen Launcher startet, der sich gleich wieder schließt, gilt es danach als beendet.

## Unterbrochene Downloads

Bricht die Verbindung ab oder beendest du den Client, klicke auf **Fortsetzen**. Es geht nahe der Stelle weiter, an der es aufgehört hat. **Verwerfen** löscht, was schon da ist.

## Spielen

**Spielen** startet das Spiel. Ist nicht klar, welche Datei das tut, fragt der Client einmal. Mit dem Zahnrad (**Startdatei und Verknüpfungen**) kannst du das später ändern.

Hat ein Spiel mehr zu starten, etwa eine Erweiterung oder einen Karteneditor, zeigt es der Pfeil neben **Spielen** (**Anderes starten**). Admins [legen diese Einträge](../admin/metadata.md#welche-dateien-das-spiel-starten) auf dem Server fest. Änderungen übernimmt der Client, wenn du die Seite des Spiels öffnest.

Die Leiste links zeigt alle Spiele auf diesem Computer. Dort startest du sie auch, wenn der Server nicht erreichbar ist. Installierte Spiele funktionieren auch weiter, wenn sie nicht mehr in der Bibliothek stehen.

### Verknüpfungen

Bei **Verknüpfungen** im Fenster zum Installieren wählst du, ob das Spiel eine Verknüpfung auf dem Desktop (**Auf dem Desktop**) und im Startmenü (**Im Startmenü**) bekommt, dort im Ordner `Archieve`. Archieve merkt sich deine Auswahl für das nächste Spiel. Über das Zahnrad auf der Seite des Spiels legst du Verknüpfungen später an oder entfernst sie.

Eine Verknüpfung startet das Spiel, ohne dass sich das Fenster von Archieve öffnet. Läuft Archieve noch nicht, startet es neben der Uhr. Lässt sich das Spiel nicht starten, öffnet sich das Fenster und nennt den Grund.

Du kannst Verknüpfungen umbenennen. Beim Deinstallieren des Spiels werden sie gelöscht, außer du hast sie in einen anderen Ordner verschoben. Spiele, die du [aus dem Web](install-from-web.md) installierst, bekommen zunächst keine. Deinstallierst du Archieve selbst, lösche übrige Verknüpfungen von Hand.

Verknüpfungen öffnen eine Adresse wie `archieve://start/…`. Sie kann nur ein Spiel starten, das schon installiert ist, und nur mit der eingestellten Startdatei.

## Ein Spiel aktualisieren

Hat der Server eine neuere Version, steht das auf der Seite des Spiels und in der Leiste (**Update verfügbar**). Klicke auf **Aktualisieren**. Die neueste Version ist die erste angebotene in der [Reihenfolge auf dem Server](../admin/versions.md#reihenfolge), auch wenn ein Admin sie selbst festgelegt hat.

Der Client nimmt die Updates dazwischen oder die ganze neue Version, je nachdem, was weniger zu laden ist. Er schreibt nur geänderte Dateien und braucht auch nur dafür Platz. Spielen kannst du weiter, bis die neuen Dateien eingesetzt werden. Geht vorher etwas schief, bleibt die alte Version spielbar, und mit **Fortsetzen** geht es weiter.

**Deine eigenen Dateien** im Ordner des Spiels:

- Dateien, die du hinzugefügt hast, bleiben, zum Beispiel Spielstände.
- Hast du eine Datei geändert und das Update bringt eine neue mit, gilt die neue. Deine kommt in den Ordner `Gesicherte Dateien` im Ordner des Spiels, und die Seite weist dich darauf hin.
- Hast du eine Datei geändert, die das Update gar nicht ändert oder nur löscht, bleibt deine.

Bei Spielen, die mit Version 0.1.0 installiert wurden, weiß der Client nicht, was du geändert hast. Er hebt dann jede ersetzte Datei in `Gesicherte Dateien` auf und löscht nichts. Läuft alles, kannst du diesen Ordner löschen.

## Ein Spiel entfernen

Der Papierkorb (**Deinstallieren**) löscht den ganzen Ordner des Spiels.

Mehrere Spiele auf einmal entfernst du in den [Einstellungen](#was-den-platz-belegt).

> [!WARNING]
> Spielstände, die in diesem Ordner liegen, werden mitgelöscht. Kopiere sie vorher, wenn du sie behalten willst.

Der Client löscht nur Ordner, die er selbst angelegt hat. Er erkennt sie an der Datei `.archieve.json`, lass sie also liegen. Die Datei `.archieve-files.json` daneben braucht er für Updates.

## Was er noch nicht kann

- Installer ausführen, zum Beispiel die von GOG. Spiele, von denen es nur den gibt, stehen noch nicht in der Bibliothek.
- Installieren, was ein Spiel braucht, etwa Visual C++ oder DirectX. Meldet ein Spiel, dass etwas fehlt, installiere es von Microsoft.

## Wenn etwas nicht klappt

**Der Server wird nicht gefunden.** Gib die Adresse genau wie im Browser ein, mit dem Port. Mit **Anderer Server** auf der Anmeldeseite änderst du sie.

**Nicht genug Platz.** Die Meldung nennt, wie viel fehlt. Mach Platz frei und klicke auf **Fortsetzen**. Oder klicke auf **Verwerfen**, [trag einen Ordner](#installationsordner) auf einem anderen Laufwerk ein, klicke wieder auf **Installieren** und wähle ihn bei **Installieren in**. Mit **Als Standard** landen auch die nächsten Spiele dort.

**Ein Spiel startet nicht.** Wähle mit dem Zahnrad (**Startdatei und Verknüpfungen**) eine andere Datei. Manche Spiele brauchen Software, die auf deinem Computer fehlt, siehe oben.
