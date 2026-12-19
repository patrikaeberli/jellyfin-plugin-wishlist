using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wishlist;

/// <summary>Sucht Titel in der Bibliothek – zuerst per TMDB-ID, sonst per Name + Jahr.</summary>
public class LibraryLookup
{
    private readonly ILibraryManager _library;

    public LibraryLookup(ILibraryManager library) => _library = library;

    public static bool TypeMatches(BaseItem i, string type) => type == "Serie" ? i is Series : i is Movie;

    public BaseItem? Find(string? tmdbId, string type, string title, int? year)
    {
        if (!string.IsNullOrEmpty(tmdbId))
        {
            var byId = _library.GetItemList(new InternalItemsQuery
            {
                Recursive = true,
                HasAnyProviderId = new Dictionary<string, string> { ["Tmdb"] = tmdbId },
            }).FirstOrDefault(i => TypeMatches(i, type));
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
            .FirstOrDefault(i => TypeMatches(i, type) && (year == null || i.ProductionYear == null || i.ProductionYear == year));
    }
}

/// <summary>
/// Erfüllt Wünsche automatisch, sobald der Titel in der Bibliothek auftaucht,
/// und benachrichtigt die Wünschenden auf allen gerade offenen Geräten.
/// </summary>
public class WishFulfiller : IHostedService, IDisposable
{
    private readonly ILibraryManager _library;
    private readonly ISessionManager _sessions;
    private readonly WishStore _store;
    private readonly LibraryLookup _lookup;
    private readonly ILogger<WishFulfiller> _log;
    private Timer? _timer;

    public WishFulfiller(ILibraryManager library, ISessionManager sessions, WishStore store, LibraryLookup lookup, ILogger<WishFulfiller> log)
    {
        _library = library;
        _sessions = sessions;
        _store = store;
        _lookup = lookup;
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded += OnItemChanged;
        _library.ItemUpdated += OnItemChanged;   // TMDB-ID kommt oft erst nach dem Metadaten-Abruf
        // Sicherheitsnetz: alle offenen Wünsche regelmässig prüfen
        _timer = new Timer(_ => CheckAll(), null, TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(30));
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _library.ItemAdded -= OnItemChanged;
        _library.ItemUpdated -= OnItemChanged;
        _timer?.Change(Timeout.Infinite, Timeout.Infinite);
        return Task.CompletedTask;
    }

    public void Dispose() => _timer?.Dispose();

    private void OnItemChanged(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var item = e.Item;
            if (item is not Movie && item is not Series)
            {
                return;
            }

            var tmdb = item.ProviderIds != null && item.ProviderIds.TryGetValue("Tmdb", out var t) ? t : null;
            var type = item is Series ? "Serie" : "Film";
            var match = _store.GetAll().FirstOrDefault(w => w.IsOpen && w.Type == type &&
                ((!string.IsNullOrEmpty(tmdb) && w.TmdbId == tmdb)
                 || (string.Equals(w.Title, item.Name, StringComparison.OrdinalIgnoreCase) && (w.Year == null || w.Year == item.ProductionYear))));
            if (match != null)
            {
                Complete(match.Id, item.Id.ToString("N"));
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Wunschliste: Prüfung nach Bibliotheksänderung fehlgeschlagen");
        }
    }

    private void CheckAll()
    {
        try
        {
            foreach (var w in _store.GetAll().Where(w => w.IsOpen))
            {
                var item = _lookup.Find(w.TmdbId, w.Type, w.Title, w.Year);
                if (item != null)
                {
                    Complete(w.Id, item.Id.ToString("N"));
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Wunschliste: regelmässige Prüfung fehlgeschlagen");
        }
    }

    /// <summary>Wunsch erfüllen + Live-Meldung. Auch für „✓ Erfüllt“ von Admins.</summary>
    public Wish? Complete(Guid wishId, string? itemId)
    {
        var w = _store.Fulfill(wishId, itemId);
        if (w == null)
        {
            return null;
        }

        _log.LogInformation("Wunschliste: „{Title}“ erfüllt", w.Title);
        _ = NotifyLiveAsync(w);
        return w;
    }

    /// <summary>Nachricht an alle offenen Jellyfin-Sitzungen der Wünschenden (auch native TV-Apps).</summary>
    private async Task NotifyLiveAsync(Wish w)
    {
        var userIds = w.Requesters.Select(r => Guid.TryParse(r.UserId, out var g) ? g : Guid.Empty).ToHashSet();
        var text = $"„{w.Title}“{(w.Year != null ? $" ({w.Year})" : "")}, den du gewünscht hast, ist jetzt da!";
        foreach (var s in _sessions.Sessions.Where(s => userIds.Contains(s.UserId)).ToList())
        {
            try
            {
                await _sessions.SendMessageCommand(
                    null,
                    s.Id,
                    new MessageCommand { Header = "🎬 Wunsch erfüllt", Text = text, TimeoutMs = 15000 },
                    CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Wunschliste: Meldung an Sitzung {Session} fehlgeschlagen", s.Id);
            }
        }
    }
}
