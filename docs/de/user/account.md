# Dein Konto

Klicke im Browser in der oberen Leiste auf deinen Namen.

Im [Windows-Client](windows-client.md) klickst du auf deinen Namen und dann auf **Kontoeinstellungen**. Dort wählst du die Sprache der Beschreibungen. Dein Passwort, die Zwei-Faktor-Anmeldung und Passkeys änderst du nur im Browser: **Im Web öffnen** führt dorthin, beim ersten Mal meldest du dich dort an. **Abmelden** findest du ebenfalls unter deinem Namen.

## Sprache der Beschreibungen

Wähle Deutsch oder Englisch. Das gilt nur für die Beschreibungen der Spiele, die Oberfläche bleibt deutsch. Fehlt ein Text in deiner Sprache, siehst du den anderen. Die Wahl hängt an deinem Konto und gilt deshalb überall.

## Passwort ändern

Gib das aktuelle und das neue ein, mit mindestens 10 Zeichen. Alle anderen Geräte werden abgemeldet, auch [verbundene PCs](install-from-web.md#deine-pcs).

## Zwei-Faktor-Anmeldung

Damit reicht dein Passwort allein nicht mehr: Beim Anmelden brauchst du zusätzlich einen Code aus einer App auf deinem Handy. Das ist freiwillig. Du brauchst eine Authenticator-App, zum Beispiel Aegis, 2FAS, Google Authenticator oder die in deinem Passwortmanager. Es klappt auch ohne HTTPS.

1. Klicke unter **Zwei-Faktor-Anmeldung** auf **Einrichten**.
2. Scanne den QR-Code mit der App oder tippe den Schlüssel darunter ab.
3. Gib den Code aus der App und dein Passwort ein. Klicke dann auf **Einschalten**.
4. Bewahre die zehn Wiederherstellungscodes auf, zum Beispiel im Passwortmanager oder auf Papier. Sie werden nur dieses eine Mal angezeigt.

Ab dann fragen Browser und Windows-Client nach dem Passwort auch nach einem Code. Geräte, die schon angemeldet sind, bleiben es. Willst du sie abmelden, ändere dein Passwort.

**Handy verloren?** Klicke beim Anmelden auf **Wiederherstellungscode verwenden**. Jeder gilt einmal. In deinem Konto siehst du, wie viele übrig sind, und erstellst neue, die die alten ersetzen. Ohne Wiederherstellungscodes kann ein Admin sie [zurücksetzen](../admin/users.md#handy-verloren).

Wird ein Code nie angenommen, prüfe, ob Handy und Server dieselbe Uhrzeit haben. Davon hängen die Codes ab.

## Passkeys

Mit einem Passkey meldest du dich mit Fingerabdruck, Gesicht oder PIN deines Geräts an, ohne Passwort oder Code zu tippen. Er liegt auf deinem Handy, deinem Computer, in deinem Passwortmanager oder auf einem Sicherheitsschlüssel. Du kannst mehrere haben.

1. Klicke unter **Passkeys** auf **Passkey hinzufügen**.
2. Gib dein Passwort ein, mit Zwei-Faktor-Anmeldung auch einen Code, und einen Namen, an dem du ihn später erkennst.
3. Dein Browser fragt, wo der Passkey liegen soll, und nach Fingerabdruck, Gesicht oder PIN.

Ab dann reicht auf der Anmeldeseite **Mit Passkey anmelden**. Er zählt als beide Faktoren, ein Code wird nicht verlangt. Dein Passwort gilt weiter. Der Windows-Client kennt keine Passkeys: Dort meldest du dich mit Passwort an, und mit Code, falls du einen benutzt.

Die Browser stellen zwei Bedingungen: Die Adresse beginnt mit `https://`, und sie hat einen Namen, keine IP-Adresse wie `192.168.1.20`. Fehlt etwas davon, steht es auf deiner Kontoseite. Ein Passkey gehört zu der Adresse, unter der du ihn angelegt hast. Unter einer anderen geht er nicht.

Geht ein Gerät verloren, lösche seinen Passkey in deinem Konto. Ein neues Passwort allein reicht dafür nicht.

## Konto löschen

Das kann nur ein Admin, unter **Verwaltung** > **Nutzer**. Installierte Spiele bleiben auf deinem Computer.
