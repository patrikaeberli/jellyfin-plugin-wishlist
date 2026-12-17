using System.Reflection;
using System.Security.Claims;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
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
    private readonly WishStore _store;

    public WishController(IProviderManager providers, WishStore store)
    {
        _providers = providers;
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
            .ToList();

        return Ok(result);
    }

    // ---- Wünsche lesen: Admins sehen alle, normale User nur ihre eigenen ----
    [HttpGet("Wishes")]
    [Authorize]
    public IActionResult GetWishes()
    {
        var all = _store.GetAll().OrderByDescending(w => w.Created);
        return Ok(IsAdmin ? all : all.Where(w => w.UserId == UserId));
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
            UserId = UserId,
            UserName = User.FindFirstValue(ClaimTypes.Name) ?? "?",
        };

        return _store.Add(wish, out var existing)
            ? Ok(new { ok = true, message = $"„{wish.Title}“ ist auf der Wunschliste." })
            : Ok(new { ok = false, message = $"„{existing.Title}“ wurde schon von {existing.UserName} gewünscht." });
    }

    // ---- Wunsch löschen (nur Admins, z.B. wenn erledigt) ----
    [HttpDelete("Wishes/{id}")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult DeleteWish(Guid id) => _store.Remove(id) ? NoContent() : NotFound();

    // ---- Helfer ----
    private string UserId => User.FindFirstValue("Jellyfin-UserId") ?? "";

    private bool IsAdmin => User.IsInRole("Administrator");

    private static Suggestion Map(RemoteSearchResult r, string type) => new(
        r.Name ?? "",
        r.ProductionYear,
        type,r.ProviderIds != null && r.ProviderIds.TryGetValue(nameof(MediaBrowser.Model.Entities.MetadataProvider.Tmdb), out var tmdb) ? tmdb : null,r.ProviderIds != null && r.ProviderIds.TryGetValue(MetadataProvider.Tmdb.ToString(), out var tmdb) ? tmdb : null,
        r.ImageUrl,
        r.Overview);
}

public record Suggestion(string Title, int? Year, string Type, string? TmdbId, string? ImageUrl, string? Overview);

public class WishRequest
{
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string? Type { get; set; }
    public string? TmdbId { get; set; }
    public string? ImageUrl { get; set; }
}
