# Datenschutz und Sicherheit

Es gibt keine Telemetrie, kein Konto bei uns und keine Cloud. Dein Browser und der Client sprechen nur mit deinem Server, auch für Updates des Clients.

## Was deinen Server verlässt

| An | Wann | Was |
|---|---|---|
| Steam, GOG | für jedes Spiel | der Titel, um Cover, Angaben und Texte zu finden |
| Steam, GOG, Wikidata | wenn jemand ein Spiel für einen [Wunsch](wishes.md) sucht | der Suchtext |
| Steam, GOG | für Preise von Wünschen, höchstens einmal am Tag | Nummer oder Titel des Spiels |
| Wikidata | für jedes Spiel | der Titel, um Spiele zu finden, die bei Steam oder GOG anders heißen |
| SteamGridDB | nur mit deinem Schlüssel | der Titel |
| Twitch | nur wenn du [IGDB](metadata.md#igdb) einrichtest | dessen Client-ID und Client-Secret |
| IGDB | nur wenn du es einrichtest | der Titel unsicherer Spiele und von Spielen, deren Texte gesammelt werden, und der Suchtext auf der Seite zur Zuordnung |
| Der KI-Anbieter deiner Wahl | nur wenn du ihn einrichtest | Titel, Edition und die gefundenen Texte |

Wikipedia wird nicht mehr gefragt.

Diese Dienste sehen auch die Adresse deines Internetanschlusses. Für ein einzelnes Spiel schaltest du die Suche ab, indem du in der [Zuordnung](metadata.md#zuordnung) keinen Eintrag markierst, die erste Suche läuft aber schon kurz nach dem Hinzufügen. Einen Schalter für die ganze Bibliothek gibt es noch nicht.

Bilder und Texte werden einmal geladen und kommen danach von deinem Server. Die Schriften auch.

## Was gespeichert wird

- **Passwörter** nur als Prüfwert (PBKDF2).
- **Der Schlüssel der Zwei-Faktor-Anmeldung** im Klartext in der Datenbank, weil der Server daraus die Codes berechnet. Wiederherstellungscodes nur als Prüfwert.
- **Passkeys** nur als öffentliche Schlüssel, mit Namen, zugehöriger Adresse und wann sie angelegt und zuletzt benutzt wurden. Der geheime Teil bleibt auf dem Gerät.
- **Anmeldungen** gelten 30 Tage und verlängern sich bei Nutzung. Wer sein Passwort ändert, meldet damit alle anderen Geräte ab.
- **Einladungen** gelten 7 Tage und für ein Konto.
- **Wünsche** mit den Namen derer, die sie teilen. Die Namen sehen nur Admins.
- **Der Schlüssel der KI** im Klartext in `/data/ai.json`, lesbar nur auf dem Server. Die Oberfläche zeigt ihn nie wieder an.
- **Der Zugang zu IGDB** (Client-ID und Client-Secret) im Klartext in `/data/igdb.json`, lesbar nur auf dem Server. Er steht nicht in der Datenbank und nicht in ihren Sicherungen, und die Oberfläche zeigt ihn nie wieder an.
- **PCs**, auf denen ihr Nutzer das [Installieren aus dem Web](../user/install-from-web.md) erlaubt hat: Name, Installationsordner mit freiem Platz, installierte Spiele und wann der PC zuletzt da war. In der Oberfläche sieht sie nur dieser Nutzer. Sie werden gelöscht, wenn er das ausschaltet oder der PC abgemeldet wird.
- **Der Client** legt seine Anmeldung unverschlüsselt in deinem Windows-Benutzerordner ab.

Archieve hält nicht fest, wer was spielt.

## Empfehlungen

- Stelle Archieve nicht ohne HTTPS ins Internet. Am sichersten ist ein VPN, siehe [Reverse Proxy und HTTPS](reverse-proxy.md).
- Lade nur Leute ein, denen du vertraust: Jedes Konto kann jedes Spiel laden.
- Teile Spiele nur mit Leuten, die sie nutzen dürfen.

Melde Sicherheitsprobleme bitte vertraulich, siehe [SECURITY.md](../../../SECURITY.md).
