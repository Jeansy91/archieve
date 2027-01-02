# Spieleordner

Jeder Unterordner ist ein Spiel. Auch eine einzelne ZIP- oder 7z-Datei ist ein Spiel.

```
games/
  Kilometer Null [Gold Edition] (2021)/
    data/
    Kilometer.exe
  Nordlicht (2019)/
    v1.2.7z
  Halbmast (2017).zip
```

Hast du etwas hinzugefügt oder geändert, klicke unter **Verwaltung** > **Übersicht** auf **Ordner einlesen**. Von selbst schaut Archieve nicht nach.

## Namen

Am besten ist das Muster `Titel [Edition] (Jahr)`. Edition und Jahr darfst du weglassen. Das Jahr hilft aber sehr, das richtige Cover und die richtige Beschreibung zu finden, etwa wenn es ein Original und eine Neuauflage gibt.

| Ordner | Wird zu |
|---|---|
| `Nordlicht (2019)` | Titel „Nordlicht“, Jahr 2019 |
| `Kilometer Null [Gold Edition] (2021)` | dazu die Edition „Gold Edition“ |
| `Kilometer_Null` | Titel „Kilometer Null“ |

Benennst du einen Ordner um, erkennt Archieve das Spiel wieder. Fehlt ein Ordner, verschwindet das Spiel aus der Bibliothek und kommt mit dem Ordner zurück.

Ordner, deren Name mit `_` oder `.` beginnt, überspringt Archieve.

**Verwaltung** > **Spieldateien** zeigt, welche Ordner [nicht zu deinem Muster passen](versions.md#regeln-und-prüfung).

## Was als Spiel zählt

- **Archive:** `.7z` und `.zip`. RAR und geteilte Archive (`.7z.001`) erkennt Archieve nicht.
- **Entpackt:** die Dateien eines portablen Spiels, direkt im Ordner des Spiels oder in einem [Versionsordner](versions.md).
- **Installer und Disc-Abbilder:** Archieve führt das Spiel in der **Verwaltung**, aber nicht in der Bibliothek.

Spiele von GOG erkennt Archieve an ihren Dateien, egal wo sie liegen. Nur in 7z-Archive schaut es dafür nicht hinein.

## Vom Ordner in die Bibliothek

Die Bibliothek zeigt nur Spiele, die

1. **zugeordnet** sind: Archieve ist [sicher](metadata.md#zuordnung), welches Spiel es ist, oder ein Admin hat entschieden, auch dass es keinen Eintrag gibt, und
2. **installierbar** sind: Es gibt eine Version als 7z, ZIP oder entpackt, und ein Admin hat die Datei bestätigt, die sie startet.

Alles andere wartet unter **Verwaltung** > **Spiele**, wo es nur Admins sehen:

- **Nicht zugeordnet:** Stimmt die Vermutung, klicke auf **Stimmt**, sonst auf **Auswählen**.
- **Ohne Installation:** Archieve sucht in den Spielen nach der Startdatei. Wo genau eine passt, sieh die Liste durch und klicke auf **Alle N freigeben**. Sonst wähle die Datei und klicke auf **Freigeben**. **Rückgängig** nimmt es zurück, **Öffnen** führt zu [Versionen und Startdateien](metadata.md#welche-dateien-das-spiel-starten).

![Spiele, die auf ihre Freigabe warten, mit den gefundenen Startdateien](../../screenshots/install-light.webp)

Dort warten auch Spiele, von denen es nur einen Installer von GOG gibt, weil der Client den noch nicht ausführen kann. Du musst nichts tun: Sobald er es kann, erscheinen sie von selbst. Disc-Abbilder und andere Installer werden nicht unterstützt. Lege bei so einem Spiel eine 7z- oder ZIP-Datei oder einen entpackten Ordner dazu.

Freigeben heißt nur, die Startdatei zu speichern, sie steht also in der `game.nfo` des Spiels. Ein Spiel verlässt die Bibliothek wieder, wenn du seine Startdateien entfernst oder [keine seiner Versionen](versions.md#welche-versionen-angeboten-werden) anbietest. Installierte Spiele funktionieren im Client weiter.

## Weitere Ordner

Du kannst beliebig viele Ordner verwenden. Lege neben der `compose.yaml` eine `compose.override.yaml` an, mit einer Zeile pro Ordner:

```yaml
services:
  archieve:
    volumes:
      - /mnt/user/spiele-gog:/more-games/gog
      - /mnt/user/spiele-alt:/more-games/alt
```

Links steht der Pfad auf deinem Server, hinter `/more-games/` ein Name deiner Wahl. Ändere diesen Namen später nicht, sonst hält Archieve die Spiele darin für neue. Starte mit `docker compose up -d` neu und lies die Ordner ein. Entfernst du eine Zeile, verschwinden ihre Spiele beim nächsten Einlesen.

## Schreibrecht

Archieve ändert nie den Inhalt deiner Spieldateien und benennt oder ersetzt sie nur, wenn ein Admin [darauf klickt](versions.md#regeln-und-prüfung). Es legt Bilder und eine Datei `game.nfo` dazu, siehe [Cover, Angaben und Zuordnung](metadata.md#was-im-ordner-liegt). Dafür muss der Nutzer 1654 schreiben dürfen.

- **Ein Ordner nur für Archieve:** `sudo chown -R 1654:1654 /pfad/zu/spielen`, nach neuen Spielen noch einmal
- **Ein Ordner, den auch andere nutzen,** behält seinen Besitzer, wenn du dem Nutzer 1654 zusätzlich Zugriff gibst:

  ```sh
  sudo setfacl -R -m u:1654:rwX,d:u:1654:rwX /pfad/zu/spielen
  ```

  Der Befehl steckt im Paket `acl`, und das Dateisystem muss ACLs unterstützen. Ordner, die du verschiebst statt kopierst, behalten ihre alten Rechte. Führe ihn danach noch einmal aus. Auf einem NAS geht dasselbe oft in dessen Weboberfläche.

Darf Archieve nicht schreiben, funktioniert alles andere trotzdem. Nach dem Einlesen sagt es dir, wie viele Ordner das betrifft.
