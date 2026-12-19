using System.Reflection;
using System.Security.Claims;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Providers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.Wishlist;

/// <summary>
/// HTTP-API des Plugins. Erreichbar unter http://jellyfin:8096/Wishlist/...
/// [Authorize] = nur eingeloggte Jellyfin-User (Token wird von Jellyfin geprüft).
/// </summary>
[ApiController]
[Route("Wishlist")]
public class WishController : ControllerBase
{
    private readonly IProviderManager _providers;
    private readonly ILibraryManager _library;
    private readonly WishStore _store;
    private readonly LibraryLookup _lookup;
    private readonly WishFulfiller _fulfiller;
    private readonly TmdbCollections _collections;

    public WishController(IProviderManager providers, ILibraryManager library, WishStore store, LibraryLookup lookup, WishFulfiller fulfiller, TmdbCollections collections)
    {
        _providers = providers;
        _library = library;
        _store = store;
        _lookup = lookup;
        _fulfiller = fulfiller;
        _collections = collections;
    }

    // ---- Script für das Web-UI (ohne Login, wird beim Laden der Seite geholt) ----
    [HttpGet("script.js")]
    [AllowAnonymous]
    public IActionResult Script()
    {
        var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("Jellyfin.Plugin.Wishlist.Web.wishlist.js");
        if (stream == null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, "application/javascript; charset=utf-8");
    }

    // ---- Bild für die Kachel „Wunschliste“ (ohne Login) ----
    [HttpGet("tile.png")]
    [AllowAnonymous]
    public IActionResult Tile()
    {
        var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("Jellyfin.Plugin.Wishlist.Web.tile.png");
        if (stream == null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=86400";
        return File(stream, "image/png");
    }

    // ---- Vorschläge: nutzt die Metadaten-Provider von Jellyfin (TMDB etc.), kein eigener API-Key nötig ----
    [HttpGet("Search")]
    [Authorize]
    public async Task<IActionResult> Search([FromQuery] string q, CancellationToken ct)
    {
        q = (q ?? "").Trim();
        if (q.Length < 2)
        {
            return Ok(Array.Empty<object>());
        }

        var movieTask = _providers.GetRemoteSearchResults<Movie, MovieInfo>(
            new RemoteSearchQuery<MovieInfo> { SearchInfo = new MovieInfo { Name = q, MetadataLanguage = "de", MetadataCountryCode = "CH" } }, ct);
        var seriesTask = _providers.GetRemoteSearchResults<Series, SeriesInfo>(
            new RemoteSearchQuery<SeriesInfo> { SearchInfo = new SeriesInfo { Name = q, MetadataLanguage = "de", MetadataCountryCode = "CH" } }, ct);

        // Filmreihen nur, wenn wir ihre Teile auch laden können
        var boxSetTask = _collections.Available
            ? _providers.GetRemoteSearchResults<BoxSet, BoxSetInfo>(
                new RemoteSearchQuery<BoxSetInfo> { SearchInfo = new BoxSetInfo { Name = q, MetadataLanguage = "de", MetadataCountryCode = "CH" } }, ct)
            : Task.FromResult<IEnumerable<RemoteSearchResult>>(Array.Empty<RemoteSearchResult>());

        IEnumerable<RemoteSearchResult> movies = Array.Empty<RemoteSearchResult>();
        IEnumerable<RemoteSearchResult> series = Array.Empty<RemoteSearchResult>();
        IEnumerable<RemoteSearchResult> boxSets = Array.Empty<RemoteSearchResult>();
        try { movies = await movieTask.ConfigureAwait(false); } catch { /* Provider offline → einfach leer */ }
        try { series = await seriesTask.ConfigureAwait(false); } catch { }
        try { boxSets = await boxSetTask.ConfigureAwait(false); } catch { }

        // Filmreihen zuoberst – wer "John Wick" tippt, will meist die ganze Reihe
        var result = boxSets.Take(3).Select(r => Map(r, "Filmreihe")).Where(r => r.TmdbId != null)
            .Concat(movies.Take(8).Select(r => Map(r, "Film")))
            .Concat(series.Take(8).Select(r => Map(r, "Serie")))
            .GroupBy(r => (r.Title.ToLowerInvariant(), r.Year, r.Type))   // Duplikate verschiedener Provider
            .Select(g => g.First())
            .Select(s =>
            {
                // Schon auf dem Server? → im UI "Schon vorhanden" statt "Wünschen"
                if (s.Type == "Filmreihe")
                {
                    return s;
                }

                var item = _lookup.Find(s.TmdbId, s.Type, s.Title, s.Year);
                return item == null ? s : s with { InLibrary = true, LibraryItemId = item.Id.ToString("N") };
            })
            .ToList();

        return Ok(result);
    }

    // ---- Filmreihe: alle erschienenen Filme mit Status (vorhanden / gewünscht) ----
    [HttpGet("Collection/{tmdbId}")]
    [Authorize]
    public async Task<IActionResult> Collection(string tmdbId, CancellationToken ct)
    {
        var info = await _collections.GetAsync(tmdbId, ct).ConfigureAwait(false);
        if (info == null)
        {
            return NotFound(new { message = "Filmreihe konnte nicht geladen werden." });
        }

        var me = UserId;
        var open = _store.GetAll().Where(w => w.IsOpen && w.Type == "Film").ToList();
        return Ok(new
        {
            info.TmdbId,
            info.Name,
            Parts = info.Parts.Select(p =>
            {
                var item = _lookup.Find(p.TmdbId, "Film", p.Title, p.Year);
                var wish = open.FirstOrDefault(w => w.TmdbId == p.TmdbId);
                return new
                {
                    p.TmdbId,
                    p.Title,
                    p.Year,
                    p.ImageUrl,
                    InLibrary = item != null,
                    LibraryItemId = item?.Id.ToString("N"),
                    Wished = wish != null,
                    WishedByMe = wish?.Requesters.Any(r => r.UserId == me) ?? false,
                };
            }),
        });
    }

    // ---- Filmreihe: alle fehlenden Filme als Einzelwünsche speichern ----
    [HttpPost("Collection/{tmdbId}/Wish")]
    [Authorize]
    public async Task<IActionResult> WishCollection(string tmdbId, CancellationToken ct)
    {
        var info = await _collections.GetAsync(tmdbId, ct).ConfigureAwait(false);
        if (info == null)
        {
            return NotFound(new { message = "Filmreihe konnte nicht geladen werden." });
        }

        var who = new Requester { UserId = UserId, UserName = User.FindFirstValue(ClaimTypes.Name) ?? "?" };
        int added = 0, already = 0, present = 0;
        foreach (var p in info.Parts)
        {
            if (_lookup.Find(p.TmdbId, "Film", p.Title, p.Year) != null)
            {
                present++;
                continue;
            }

            var wish = new Wish { Title = p.Title, Year = p.Year, Type = "Film", TmdbId = p.TmdbId, ImageUrl = p.ImageUrl };
            var r = _store.Add(wish, new Requester { UserId = who.UserId, UserName = who.UserName }, out _);
            if (r == AddResult.AlreadyMine)
            {
                already++;
            }
            else
            {
                added++;
            }
        }

        string Films(int n) => n == 1 ? "1 Film" : $"{n} Filme";
        var message = added > 0
            ? $"Du wünschst {Films(added)} aus „{info.Name}“."
            : already > 0
                ? $"Du hast alle fehlenden Filme aus „{info.Name}“ bereits gewünscht."
                : $"Alle Filme aus „{info.Name}“ sind schon da.";
        return Ok(new { ok = added > 0, message, added, already, present });
    }

    // ---- Admin: Woher kommen die Filmreihen? (für die Einstellungsseite) ----
    [HttpGet("CollectionStatus")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult CollectionStatus() => Ok(new { source = _collections.Source });

    // ---- Speicherplatz aller Laufwerke, auf denen Bibliotheken liegen ----
    [HttpGet("Storage")]
    [Authorize]
    public IActionResult Storage()
    {
        // Alle Mountpoints, längste zuerst (damit /mnt/media vor / gewinnt)
        var drives = DriveInfo.GetDrives()
            .Where(d => { try { return d.IsReady && d.TotalSize > 0; } catch { return false; } })
            .OrderByDescending(d => d.RootDirectory.FullName.Length)
            .ToList();

        // Für jeden Bibliothekspfad das Laufwerk finden, jedes Laufwerk nur einmal zählen
        var used = new Dictionary<string, DriveInfo>();
        foreach (var path in _library.GetVirtualFolders().SelectMany(f => f.Locations ?? Array.Empty<string>()))
        {
            var full = Path.GetFullPath(path).TrimEnd('/') + "/";
            var drive = drives.FirstOrDefault(d => full.StartsWith(d.RootDirectory.FullName.TrimEnd('/') + "/", StringComparison.Ordinal));
            if (drive != null)
            {
                used[drive.RootDirectory.FullName] = drive;
            }
        }

        if (used.Count == 0)
        {
            return Ok(new { available = false });
        }

        // Dasselbe Dateisystem an zwei Mountpoints (z.B. Bind-Mounts im LXC) nur einmal zählen
        var unique = used.Values.GroupBy(d => (d.TotalSize, d.AvailableFreeSpace)).Select(g => g.First()).ToList();
        long total = unique.Sum(d => d.TotalSize);
        long free = unique.Sum(d => d.AvailableFreeSpace);
        long usedBytes = total - free;
        var percent = (int)Math.Round(usedBytes * 100.0 / total);

        return Ok(new
        {
            available = true,
            usedBytes,
            totalBytes = total,
            percent,
            // ok < 75 % ≤ warn < 90 % ≤ full
            level = percent >= 90 ? "full" : percent >= 75 ? "warn" : "ok",
        });
    }

    // ---- Wünsche lesen: ?status=open (Standard) oder fulfilled (Verlauf).
    //      Admins sehen alle, normale User nur ihre eigenen ----
    [HttpGet("Wishes")]
    [Authorize]
    public IActionResult GetWishes([FromQuery] string? status)
    {
        var me = UserId;
        var history = status == "fulfilled";
        var mine = _store.GetAll()
            .Where(w => w.IsOpen != history)
            .Where(w => IsAdmin || w.Requesters.Any(r => r.UserId == me));

        var sorted = history
            ? mine.OrderByDescending(w => w.FulfilledAt)                                   // Verlauf: neueste zuerst
            : mine.OrderByDescending(w => w.Requesters.Count).ThenByDescending(w => w.Created);  // meistgewünscht zuoberst

        return Ok(sorted.Select(w => new
        {
            w.Id,
            w.Title,
            w.Year,
            w.Type,
            w.TmdbId,
            w.ImageUrl,
            w.Created,
            w.Status,
            w.FulfilledAt,
            w.FulfilledItemId,
            RequestedBy = w.Requesters.Select(r => r.UserName).ToList(),
        }));
    }

    // ---- Admin: als erfüllt markieren → Verlauf + Meldung an die Wünschenden ----
    [HttpPost("Wishes/{id}/Fulfill")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult FulfillWish(Guid id)
    {
        var w = _store.GetAll().FirstOrDefault(x => x.Id == id);
        if (w == null)
        {
            return NotFound();
        }

        var item = _lookup.Find(w.TmdbId, w.Type, w.Title, w.Year);
        return _fulfiller.Complete(id, item?.Id.ToString("N")) != null ? NoContent() : NotFound();
    }

    // ---- Meldungen „ist jetzt da“, die ich noch nicht gesehen habe ----
    [HttpGet("Notifications")]
    [Authorize]
    public IActionResult Notifications() => Ok(_store.Unnotified(UserId).Select(w => new
    {
        w.Id,
        w.Title,
        w.Year,
        w.Type,
        w.ImageUrl,
        ItemId = w.FulfilledItemId,
    }));

    [HttpPost("Notifications/Seen")]
    [Authorize]
    public IActionResult NotificationsSeen([FromBody] SeenRequest req)
    {
        _store.MarkNotified(UserId, req.Ids ?? new List<Guid>());
        return NoContent();
    }

    // ---- Wunsch abschicken ----
    [HttpPost("Wishes")]
    [Authorize]
    public IActionResult AddWish([FromBody] WishRequest req)
    {
        if (req.Type == "Filmreihe")
        {
            return BadRequest(new { message = "Filmreihen bitte über „Filme ansehen“ wünschen." });
        }

        if (string.IsNullOrWhiteSpace(req.Title))
        {
            return BadRequest(new { message = "Titel fehlt." });
        }

        var wish = new Wish
        {
            Title = req.Title.Trim()[..Math.Min(req.Title.Trim().Length, 200)],
            Year = req.Year,
            Type = req.Type == "Serie" ? "Serie" : "Film",
            TmdbId = req.TmdbId,
            ImageUrl = req.ImageUrl,
        };

        // Gibt es den Titel schon auf dem Server?
        var inLibrary = _lookup.Find(wish.TmdbId, wish.Type, wish.Title, wish.Year);
        if (inLibrary != null)
        {
            return Ok(new
            {
                ok = false,
                exists = true,
                itemId = inLibrary.Id.ToString("N"),
                message = $"„{inLibrary.Name}“ gibt es bereits auf dem Server.",
            });
        }

        var who = new Requester { UserId = UserId, UserName = User.FindFirstValue(ClaimTypes.Name) ?? "?" };
        var result = _store.Add(wish, who, out var stored);
        var text = WhoWishes(stored.Requesters.Count - 1, stored.Title);

        return result switch
        {
            AddResult.AlreadyMine => Ok(new { ok = false, message = text + " bereits." }),
            _ => Ok(new { ok = true, message = text + "." }),
        };
    }

    // ---- Wunsch löschen (nur Admins) – verschwindet ganz, auch aus dem Verlauf ----
    [HttpDelete("Wishes/{id}")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult DeleteWish(Guid id) => _store.Remove(id) ? NoContent() : NotFound();

    // ---- Helfer ----
    private string UserId => User.FindFirstValue("Jellyfin-UserId") ?? "";

    private bool IsAdmin => User.IsInRole("Administrator");

    /// <summary>"Du wünschst „X“" / "Du und eine weitere Person wünschen „X“" / "Du und 2 andere wünschen „X“"</summary>
    private static string WhoWishes(int others, string title) => others switch
    {
        <= 0 => $"Du wünschst „{title}“",
        1 => $"Du und eine weitere Person wünschen „{title}“",
        _ => $"Du und {others} andere wünschen „{title}“",
    };

    private static Suggestion Map(RemoteSearchResult r, string type)
    {
        string? tmdb = null;
        r.ProviderIds?.TryGetValue("Tmdb", out tmdb);
        if (string.IsNullOrEmpty(tmdb) && type == "Filmreihe")
        {
            r.ProviderIds?.TryGetValue("TmdbCollection", out tmdb);   // je nach Jellyfin-Version
        }
        return new Suggestion(r.Name ?? "", r.ProductionYear, type, tmdb, r.ImageUrl, r.Overview);
    }
}

public record Suggestion(string Title, int? Year, string Type, string? TmdbId, string? ImageUrl, string? Overview)
{
    public bool InLibrary { get; init; }

    public string? LibraryItemId { get; init; }
}

public class SeenRequest
{
    public List<Guid>? Ids { get; set; }
}

public class WishRequest
{
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string? Type { get; set; }
    public string? TmdbId { get; set; }
    public string? ImageUrl { get; set; }
}
