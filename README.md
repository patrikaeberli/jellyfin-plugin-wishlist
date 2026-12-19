# Jellyfin-Plugin „Wunschliste“

Filme, Serien und ganze Filmreihen in Jellyfin 12.4 wünschen – direkt im Web-UI.

## Funktionen

**Zugang**
- Kachel **Wunschliste** unter „My Media“ (mit eigenem Bild)
- Link **Wunschliste** in der Leiste oben (PC) und im Seitenmenü (Handy)

**Wünschen**
- Ab 3 Buchstaben Vorschläge aus Jellyfins Metadaten-Datenbanken (TMDB) – kein eigener API-Key nötig
- **Filmreihen** (z.B. „John Wick“): alle Teile anzeigen, fehlende mit einem Klick als Einzelwünsche speichern
- Schon vorhandene Titel sind als **„✓ Schon vorhanden“** markiert (Erkennung über die TMDB-ID) und direkt anklickbar
- Mehrere Personen können dasselbe wünschen: „Du wünschst …“, „Du und 2 andere wünschen …“

**Erfüllen & Benachrichtigen**
- Wünsche werden automatisch erfüllt, sobald der Titel in der Bibliothek auftaucht
- Live-Meldung an alle offenen Geräte der Wünschenden (auch native TV-Apps) und Popup beim nächsten Öffnen im Web
- Tab **Verlauf** mit allen erfüllten Wünschen

**Für Admins**
- Alle Wünsche mit Namen und Zähler, meistgewünscht zuoberst
- **✓ Erfüllt** (in den Verlauf, mit Benachrichtigung) oder **🗑 Löschen** (verschwindet ganz)
- **Speicheranzeige**: grün / orange ab 75 % / rot ab 90 % mit Hinweis „mehr Speicherplatz nötig“

## Installation

1. **Dashboard → Plugins → Repositories → +**
   URL: `https://raw.githubusercontent.com/patrikaeberli/jellyfin-plugin-wishlist/main/manifest.json`
2. **Katalog → Wunschliste → Installieren**
3. Jellyfin neu starten, im Browser Ctrl+Shift+R

**Nach jeder Installation / jedem Update prüfen**, dass das Plugin nur einmal installiert ist:
```bash
ls /var/lib/jellyfin/plugins/      # genau ein Ordner Wunschliste_x.y.z.0
```
Hängt Jellyfin beim Neustart und wird abgewürgt, kann die alte Version liegen bleiben → den älteren Ordner bei gestopptem Jellyfin löschen.

## Einstellungen

**Dashboard → Plugins → Wunschliste**: zeigt, ob Filmreihen verfügbar sind. Optional ein eigener TMDB-Key,
falls Jellyfins eingebaute TMDB-Anbindung nicht nutzbar ist (normalerweise leer lassen).

## Einschränkungen

Volle Bedienung nur in Web-Clients (Browser, Handy-Apps, Jellyfin Media Player, LG webOS, Samsung Tizen, Xbox).
Native TV-Apps (Android TV / Swisscom-Box, Fire TV, Apple TV) laden keine Plugin-Oberflächen – dort kommen nur die Live-Meldungen an.

## Daten

`/var/lib/jellyfin/plugins/configurations/Wishlist/wishes.json` – bleibt bei Updates und Deinstallation erhalten.

## Neue Version veröffentlichen

```bash
git pull
git add . && git commit -m "Beschreibung" && git push
git tag -a v1.0.1 -m "Was ist neu" && git push origin v1.0.1
```
Die GitHub Action baut das Plugin, erstellt das Release und trägt die Version in `manifest.json` ein.

## Aufbau

```
src/Jellyfin.Plugin.Wishlist/
  Plugin.cs             Name, GUID, Einstellungen
  ScriptInjection.cs    Dienste anmelden; Script in index.html, Menülink in config.json
  WishController.cs     API /Wishlist/... (Suche, Wünsche, Filmreihen, Speicher, Meldungen)
  WishStore.cs          wishes.json
  Fulfillment.cs        Bibliotheks-Abgleich, automatisch erfüllen, Live-Meldungen
  Collections.cs        Filmreihen über Jellyfins TMDB-Anbindung (oder eigenen Key)
  Configuration/        Einstellungsseite
  Web/                  wishlist.js (Oberfläche), tile.png (Kachelbild)
```

Plugin-Logo und Kachelbild: eigene Gestaltung.
