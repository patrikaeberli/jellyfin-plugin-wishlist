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

    public WishController(IProviderManager providers, ILibraryManager library, WishStore store)
    {
        _providers = providers;
        _library = library;
        _store = store;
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

        IEnumerable<RemoteSearchResult> movies = Array.Empty<RemoteSearchResult>();
        IEnumerable<RemoteSearchResult> series = Array.Empty<RemoteSearchResult>();
        try { movies = await movieTask.ConfigureAwait(false); } catch { /* Provider offline → einfach leer */ }
        try { series = await seriesTask.ConfigureAwait(false); } catch { }

        var result = movies.Take(8).Select(r => Map(r, "Film"))
            .Concat(series.Take(8).Select(r => Map(r, "Serie")))
            .GroupBy(r => (r.Title.ToLowerInvariant(), r.Year, r.Type))   // Duplikate verschiedener Provider
            .Select(g => g.First())
            .Select(s =>
            {
                // Schon auf dem Server? → im UI "Schon vorhanden" statt "Wünschen"
                var item = FindInLibrary(s.TmdbId, s.Type, s.Title, s.Year);
                return item == null ? s : s with { InLibrary = true, LibraryItemId = item.Id.ToString("N") };
            })
            .ToList();

        return Ok(result);
    }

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

    // ---- Wünsche lesen: Admins sehen alle, normale User nur ihre eigenen ----
    [HttpGet("Wishes")]
    [Authorize]
    public IActionResult GetWishes()
    {
        var me = UserId;
        var list = _store.GetAll()
            .Where(w => IsAdmin || w.Requesters.Any(r => r.UserId == me))
            .OrderByDescending(w => w.Requesters.Count)      // meistgewünscht zuoberst
            .ThenByDescending(w => w.Created)
            .Select(w => new
            {
                w.Id,
                w.Title,
                w.Year,
                w.Type,
                w.TmdbId,
                w.ImageUrl,
                w.Created,
                RequestedBy = w.Requesters.Select(r => r.UserName).ToList(),
            });
        return Ok(list);
    }

    // ---- Wunsch abschicken ----
    [HttpPost("Wishes")]
    [Authorize]
    public IActionResult AddWish([FromBody] WishRequest req)
    {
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
        var inLibrary = FindInLibrary(wish.TmdbId, wish.Type, wish.Title, wish.Year);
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

    // ---- Wunsch löschen (nur Admins, z.B. wenn erledigt) ----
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

    /// <summary>Sucht einen Titel in der Bibliothek, zuerst per TMDB-ID, sonst per Name + Jahr.</summary>
    private BaseItem? FindInLibrary(string? tmdbId, string type, string title, int? year)
    {
        bool TypeMatches(BaseItem i) => type == "Serie" ? i is Series : i is Movie;

        if (!string.IsNullOrEmpty(tmdbId))
        {
            var byId = _library.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdbId },
            }).FirstOrDefault(TypeMatches);
            if (byId != null)
            {
                return byId;
            }
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return null;
        }

        return _library.GetItemList(new InternalItemsQuery { Recursive = true, Name = title })
            .FirstOrDefault(i => TypeMatches(i) && (year == null || i.ProductionYear == null || i.ProductionYear == year));
    }

    private static Suggestion Map(RemoteSearchResult r, string type)
    {
        string? tmdb = null;
        r.ProviderIds?.TryGetValue("Tmdb", out tmdb);
        return new Suggestion(r.Name ?? "", r.ProductionYear, type, tmdb, r.ImageUrl, r.Overview);
    }
}

public record Suggestion(string Title, int? Year, string Type, string? TmdbId, string? ImageUrl, string? Overview)
{
    public bool InLibrary { get; init; }

    public string? LibraryItemId { get; init; }
}

public class WishRequest
{
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string? Type { get; set; }
    public string? TmdbId { get; set; }
    public string? ImageUrl { get; set; }
}
