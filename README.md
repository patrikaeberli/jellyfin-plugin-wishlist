# Jellyfin-Plugin „Wunschliste“

Fügt in Jellyfin 12.4 unter **My Media** eine Kachel **Wunschliste** hinzu. Ein Klick öffnet ein Fenster: Titel eintippen,
Vorschläge kommen aus den Metadaten-Datenbanken von Jellyfin (TMDB usw., kein eigener API-Key), mit „Wünschen“ abschicken.
Admins sehen alle Wünsche und können sie als erledigt entfernen.

## In Jellyfin installieren

1. **Dashboard → Plugins → Repositories → +**
   - Name: `Wunschliste`
   - URL: `https://raw.githubusercontent.com/patrikaeberli/jellyfin-plugin-wishlist/main/manifest.json`
2. **Katalog → Wunschliste → Installieren**
3. Jellyfin neu starten, im Browser Ctrl+F5

## Neue Version veröffentlichen

```bash
git add . && git commit -m "Beschreibung" && git push
git tag -a v1.0.1 -m "Was ist neu" && git push origin v1.0.1
```

Die GitHub Action baut das Plugin, erstellt das Release und trägt die Version in `manifest.json` ein.
Danach erscheint das Update in Jellyfin unter Plugins.

## Aufbau

```
.github/workflows/build.yml     Prüft bei jedem Push, ob alles kompiliert
.github/workflows/release.yml   Bei Tag v*: bauen → Release → manifest.json
manifest.json                   Plugin-Katalog, den Jellyfin abfragt
src/Jellyfin.Plugin.Wishlist/
  Jellyfin.Plugin.Wishlist.csproj   .NET 10, Jellyfin.Controller 12.4
  Plugin.cs                         Name + GUID
  ScriptInjection.cs                Hängt das Script beim Ausliefern von /web/index.html ein
  WishController.cs                 API /Wishlist/... (Search, Wishes)
  WishStore.cs                      Speichert in plugins/configurations/Wishlist/wishes.json
  Web/wishlist.js                   Kachel + Fenster im Browser
```

## API

| Methode | Pfad | Wer |
|---|---|---|
| GET | `/Wishlist/script.js` | alle |
| GET | `/Wishlist/Search?q=harr` | eingeloggt |
| GET | `/Wishlist/Wishes` | eingeloggt (Admin: alle, sonst eigene) |
| POST | `/Wishlist/Wishes` | eingeloggt |
| DELETE | `/Wishlist/Wishes/{id}` | Admin |
