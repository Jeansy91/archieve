# Aus dem Web installieren

Starte die Installation eines Spiels auf deinem PC aus jedem Browser, zum Beispiel vom Handy. Die Arbeit macht der [Windows-Client](windows-client.md) auf diesem PC.

## Einen PC verbinden

1. [Installiere den Client](windows-client.md#installieren) auf dem PC und melde dich mit deinem Konto an.
2. Wähle mindestens einen [Installationsordner](windows-client.md#installationsordner).
3. Öffne oben im Client die **Einstellungen** und schalte **Installationen aus dem Web erlauben** ein.

Der Schalter schaltet auch **Mit Windows starten** ein, damit Installationen auch nach einem Neustart ankommen. Das ist [eine eigene Einstellung](windows-client.md#starten-schließen-und-beenden): Sie bleibt an, wenn du die Installationen ausschaltest. Du kannst sie abschalten, dann warten Installationen, bis du Archieve öffnest.

Schaltest du die Installationen aus, verschwindet der PC aus dem Web.

Der Schalter gilt nur für diesen PC und diesen Server.

## Ein Spiel installieren

Öffne die Seite des Spiels im Browser und klicke auf **Installieren**. Wähle den PC und, wenn er mehrere Ordner hat, wohin das Spiel kommt. Archieve nimmt immer die neueste Version für das System des PCs.

**Ist der PC aus,** wartet die Installation und startet, sobald er wieder an ist. Aufwecken kann Archieve einen PC nicht.

**Installationen** oben zeigt alle Installationen mit ihrem Fortschritt. Dort kannst du sie abbrechen oder noch einmal versuchen, was nicht geklappt hat. Abbrechen löscht, was bis dahin geladen ist, nie ein schon installiertes Spiel.

Solange ein Spiel installiert wird, geht Windows nicht in den Ruhezustand.

## Deine PCs

**Meine PCs**, unter der Liste der Installationen und in deinem Konto, zeigt die verbundenen PCs, höchstens 20. **Entfernen** meldet den Client auf diesem PC ab. Die installierten Spiele bleiben dort.

Wenn du dein Passwort änderst, werden auch deine PCs abgemeldet. Melde dich dort neu an, um sie wieder zu verbinden.

## Wer das darf

- Nur du siehst deine PCs und installierst darauf, auch Admins können das nicht.
- Aus dem Web lassen sich Spiele nur installieren, nicht starten, aktualisieren oder entfernen.
- Ein Spiel kommt nur in einen Ordner, den du auf diesem PC gewählt hast.
- Der Server kennt den Namen des PCs, seine Installationsordner mit dem freien Platz und die installierten Spiele. Wer den Server betreibt, könnte das in der Datenbank lesen.

> [!WARNING]
> Ist dein Server aus dem Internet erreichbar, nutze HTTPS. Ohne HTTPS könnte sich unterwegs jemand als dein Server ausgeben und deinen PC Dateien laden lassen.
