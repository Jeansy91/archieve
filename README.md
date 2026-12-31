# Archieve

Selbstgehostete Spielebibliothek für dich, Familie und Freunde. Der Name verbindet *Archive* und *Achieve*.

**Stand:** Etappe 1 von 7. Es gibt Konten, Einladungen und eine leere Bibliothek. Der Import von Spielen kommt als Nächstes.

## Starten

Du brauchst Docker mit Compose.

```bash
git clone https://github.com/Jeansy91/archieve.git
cd archieve
docker compose up -d --build
```

Öffne dann `http://<dein-server>:8080` und lege dein Admin-Konto an. Mach das gleich nach dem Start: Wer die Seite zuerst öffnet, wird Admin.

Unter **Nutzer** erstellst du Einladungslinks für andere.

Die Oberfläche folgt der hellen oder dunklen Einstellung deines Systems.

## Einstellungen

| Variable | Bedeutung | Standard |
| --- | --- | --- |
| `ARCHIEVE_TRUSTED_PROXIES` | Adressen oder Netze deines Reverse Proxys, mit Komma getrennt | leer |
| `ARCHIEVE_LOGIN_ATTEMPTS_PER_MINUTE` | Erlaubte Anmeldeversuche pro Adresse und Minute | 10 |

**Zugriff von außen:** Nutze einen Reverse Proxy mit HTTPS oder ein VPN. Trage den Proxy in `ARCHIEVE_TRUSTED_PROXIES` ein. Sonst sieht Archieve alle Nutzer unter derselben Adresse, und sie teilen sich die Anmeldeversuche.

**Daten:** Alles liegt im Volume `archieve-data` unter `/data`. Willst du stattdessen einen eigenen Ordner einbinden, muss er dem Nutzer 1654 gehören, oder du setzt in der `compose.yaml` ein passendes `user:`.

## Entwickeln

| Ordner | Inhalt |
| --- | --- |
| `server/` | API in C# mit ASP.NET Core und SQLite |
| `web/` | Oberfläche in Vue und TypeScript |

```bash
cd server && ARCHIEVE_DATA=../data dotnet run --project Archieve.Server --urls http://localhost:8080
cd web && npm install && npm run dev
```

Tests: `dotnet test --solution Archieve.slnx` in `server/`, `npm run build` in `web/`.
Neue Migration: `dotnet tool restore && dotnet ef migrations add <Name> --project Archieve.Server -o Data/Migrations` in `server/`.
