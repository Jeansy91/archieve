# Beschreibungen von einer KI

Das ist freiwillig. Eine KI kann aus den Texten von Steam und GOG Beschreibungen schreiben, für alle Spiele im gleichen Aufbau, auf Deutsch und Englisch. Richtest du [IGDB](metadata.md#igdb) ein, nutzt sie auch dessen Texte. Jede Beschreibung hat eine Schlagzeile, eine Einleitung, bis zu drei Abschnitte mit Stichpunkten und einen Schlusssatz.

![Die Seite für die KI](../../screenshots/ai-light.webp)

## Einrichten

1. Öffne als Admin im Browser **Verwaltung** > **KI**.
2. Wähle den Anbieter: Gemini, Claude, OpenAI oder **Andere**.
3. Trage deinen API-Schlüssel ein. Einen kostenlosen für Gemini gibt es unter [aistudio.google.com/apikey](https://aistudio.google.com/apikey).
4. Wähle ein Modell. **Modelle laden** zeigt die des Anbieters. Wähle danach eines im Feld aus oder tippe einen Namen ein.
5. Speichere.

Das läuft im Hintergrund, ein Spiel nach dem anderen. Ist das Limit des Anbieters erreicht, etwa das Tageslimit eines kostenlosen Schlüssels, macht Archieve Pause und später von selbst weiter.

## Was die KI schreiben darf

- Sie schreibt nur für Spiele, deren [Zuordnung](metadata.md#zuordnung) sicher ist oder von dir stammt. Die Seite zeigt, wie viele deshalb fehlen. **Von der KI neu schreiben** auf dem Reiter **Metadaten** eines Spiels in der **Verwaltung** bestätigt den Eintrag und schreibt den Text. Der Knopf zeigt, dass die KI arbeitet, und der neue Text erscheint von selbst.
- Sie bekommt die gesammelten Texte und die Anweisung, nichts anderes zu verwenden. In einem zweiten Schritt wird jeder Text mit seinen Quellen verglichen und nachgebessert. Das verdoppelt die Anfragen mindestens, und Fehler sind trotzdem möglich.
- Dein eigener Text geht immer vor und wird nie überschrieben.

## Was gesendet wird

An den gewählten Anbieter gehen Titel, Edition und die Texte von Steam, GOG und IGDB. Sonst nichts.

Der Schlüssel liegt nur in `/data/ai.json`, nicht in der Datenbank und damit nicht in den [Sicherungen](backup-and-updates.md). Änderst du den Anbieter oder die Adresse, musst du ihn neu eingeben.

## Eigenes Modell

**Andere** funktioniert mit jedem Dienst, der die Schnittstelle von OpenAI versteht, zum Beispiel [Ollama](https://ollama.com) unter `http://<host>:11434/v1/`. Es braucht einen Kontext von mindestens 16.000 Tokens, stelle dort also `OLLAMA_CONTEXT_LENGTH=16384` oder mehr ein. Ohne Grafikkarte dauert ein einzelnes Spiel lange.

> [!NOTE]
> Die Verbindung zu den Anbietern ist bisher mit nachgestellten Antworten getestet. Melde dich bitte, wenn einer davon nicht funktioniert.
