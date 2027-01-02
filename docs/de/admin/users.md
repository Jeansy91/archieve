# Nutzer und Einladungen

## Jemanden einladen

1. Öffne **Verwaltung** > **Nutzer**.
2. Klicke auf **Einladungslink erstellen** und verschicke den Link. Er wird nur einmal angezeigt.

Der Link gilt 7 Tage und für genau ein Konto. Solange ihn niemand benutzt hat, kannst du ihn **Zurückziehen**.

![Nutzer und offene Einladungen](../../screenshots/users-light.webp)

## Rechte

| | Nutzer | Admin |
|---|---|---|
| Alle Spiele der Bibliothek sehen, laden und installieren | ja | ja |
| Eigenes Passwort, eigene [Zwei-Faktor-Anmeldung](../user/account.md#zwei-faktor-anmeldung), [Passkeys](../user/account.md#passkeys) und Sprache ändern | ja | ja |
| [Sich Spiele wünschen](../user/wishes.md) | ja | ja |
| Ordner einlesen, Spiele bearbeiten und freigeben, Zuordnung, KI, über Wünsche entscheiden | nein | ja |
| Andere einladen, löschen, zu Admins machen und ihre Zwei-Faktor-Anmeldung zurücksetzen | nein | ja |

Alle sehen dieselbe Bibliothek. Bearbeiten und verwalten geht nur im Browser, unter **Verwaltung**, der Windows-Client zeigt diese Funktionen nicht.

**Zum Admin machen** gibt jemandem Adminrechte, **Adminrechte entziehen** nimmt sie wieder. Dich selbst kannst du weder löschen noch herabstufen.

## Passwort vergessen

Zurücksetzen lässt es sich noch nicht. Lösche das Konto und verschicke eine neue Einladung. Verloren gehen nur Passwort, Sprache und die eigenen Wünsche, sonst hängt nichts an einem Konto.

Hat der einzige Admin sein Passwort vergessen: [von vorn anfangen](troubleshooting.md#der-einzige-admin-hat-sein-passwort-vergessen).

## Handy verloren

Wer die Zwei-Faktor-Anmeldung eingeschaltet hat, trägt in der Liste das Zeichen **2FA**. Sind Handy und Wiederherstellungscodes weg, klicke auf **2FA zurücksetzen**. Danach reicht wieder das Passwort, und die Person kann sie neu einrichten. Passkeys bleiben, den des verlorenen Handys löscht die Person in ihrem Konto. Vergewissere dich vorher, dass die Bitte wirklich von ihr kommt.

Bist du der einzige Admin, setzt du deine eigene [auf dem Server](troubleshooting.md#der-einzige-admin-hat-sein-handy-verloren) zurück.
