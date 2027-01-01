# Versionen und Updates

Im Ordner eines Spiels können mehrere Versionen liegen, jede als 7z, als ZIP oder entpackt in einem Unterordner. Der Name sagt Archieve, was es ist:

| Name | Bedeutung |
|---|---|
| `v1.2.7z` | vollständige Version 1.2 |
| `v1.1-to-v1.2.7z` | Update mit nur den Änderungen von 1.1 zu 1.2 |
| `v1.2-linux.7z` | Version für Linux |
| `v1.2-mac.7z` | Version für macOS |

Ohne System im Namen gilt Windows. Dieselben Namen gelten für `.zip` und für Ordner.

```
Nordlicht (2019)/
  v1.0.7z
  v1.0-to-v1.1.7z
  v1.1-to-v1.2.7z
  v1.2-linux.7z
```

Version 1.2 für Windows besteht hier aus der vollständigen Version 1.0 und zwei Updates. Der Client lädt alle drei und spielt sie der Reihe nach ein.

## Reihenfolge

Archieve sortiert nach der Nummer, `v1.10` ist also neuer als `v1.9`. Passen die Nummern nicht zusammen, etwa `b7` und `v2.1`, gilt die Version als neu, zu der die Updates führen, sonst die mit dem jüngsten Dateidatum.

Admins können die Reihenfolge auf der Seite des Spiels mit **Versionen sortieren** selbst festlegen.

## Was nicht zum Spiel gehört

Unterordner wie `Installer` oder `Nordlicht - Soundtrack` lässt Archieve aus. Lege Soundtracks und Handbücher unter [`Extras`](extras.md) ab, dann lassen sie sich in Archieve öffnen.

> [!NOTE]
> Der Client installiert die Version, die du wählst. Ein schon installiertes Spiel zu aktualisieren ist geplant. Bis dahin deinstalliere es und installiere es neu. Achte auf Spielstände, die im Ordner des Spiels liegen.
