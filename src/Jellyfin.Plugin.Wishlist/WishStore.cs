using System.Text.Json;
using System.Text.Json.Serialization;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.Wishlist;

/// <summary>Eine Person, die einen Titel gewünscht hat.</summary>
public class Requester
{
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public DateTime Date { get; set; } = DateTime.UtcNow;

    /// <summary>Hat die Person die Meldung „ist jetzt da“ schon gesehen?</summary>
    public bool Notified { get; set; }
}

public class Wish
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string Type { get; set; } = "Film";          // "Film" oder "Serie"
    public string? TmdbId { get; set; }
    public string? ImageUrl { get; set; }
    public DateTime Created { get; set; } = DateTime.UtcNow;

    /// <summary>"open" oder "fulfilled"</summary>
    public string Status { get; set; } = "open";

    public DateTime? FulfilledAt { get; set; }

    /// <summary>Jellyfin-Item, das den Wunsch erfüllt hat (für den Link „Ansehen“).</summary>
    public string? FulfilledItemId { get; set; }

    /// <summary>Alle, die diesen Titel wünschen (erster = ursprünglicher Wunsch).</summary>
    public List<Requester> Requesters { get; set; } = new();

    // Felder aus v1.0 – werden beim Laden in Requesters übernommen
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserName { get; set; }

    [JsonIgnore]
    public bool IsOpen => Status != "fulfilled";
}

public enum AddResult
{
    Added,          // neuer Wunsch
    Joined,         // bestehender Wunsch, Person neu dazugekommen
    AlreadyMine,    // Person hatte das schon gewünscht
}

/// <summary>
/// Speichert alle Wünsche als JSON-Datei:
/// /var/lib/jellyfin/plugins/configurations/Wishlist/wishes.json
/// </summary>
public class WishStore
{
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };
    private readonly string _file;
    private readonly object _lock = new();
    private List<Wish>? _cache;

    public WishStore(IApplicationPaths paths)
    {
        var dir = Path.Combine(paths.PluginConfigurationsPath, "Wishlist");
        Directory.CreateDirectory(dir);
        _file = Path.Combine(dir, "wishes.json");
    }

    public List<Wish> GetAll()
    {
        lock (_lock)
        {
            return Load().ToList();
        }
    }

    /// <summary>Wunsch hinzufügen oder die Person bei einem offenen, gleichen Wunsch ergänzen.</summary>
    public AddResult Add(Wish wish, Requester who, out Wish stored)
    {
        lock (_lock)
        {
            var list = Load();
            // Nur offene Wünsche zählen – ein erfüllter (und später wieder gelöschter) Titel darf neu gewünscht werden
            var existing = list.Where(w => w.IsOpen).FirstOrDefault(w =>
                (!string.IsNullOrEmpty(wish.TmdbId) && w.TmdbId == wish.TmdbId && w.Type == wish.Type)
                || (string.Equals(w.Title, wish.Title, StringComparison.OrdinalIgnoreCase) && w.Year == wish.Year && w.Type == wish.Type));

            if (existing == null)
            {
                wish.Requesters.Add(who);
                list.Add(wish);
                Save(list);
                stored = wish;
                return AddResult.Added;
            }

            stored = existing;
            if (existing.Requesters.Any(r => r.UserId == who.UserId))
            {
                return AddResult.AlreadyMine;
            }

            existing.Requesters.Add(who);
            Save(list);
            return AddResult.Joined;
        }
    }

    /// <summary>Als erfüllt markieren (wandert in den Verlauf). Gibt den Wunsch zurück, wenn er offen war.</summary>
    public Wish? Fulfill(Guid id, string? itemId)
    {
        lock (_lock)
        {
            var list = Load();
            var w = list.FirstOrDefault(x => x.Id == id && x.IsOpen);
            if (w == null)
            {
                return null;
            }

            w.Status = "fulfilled";
            w.FulfilledAt = DateTime.UtcNow;
            w.FulfilledItemId = itemId;
            Save(list);
            return w;
        }
    }

    /// <summary>Ganz entfernen – auch aus dem Verlauf.</summary>
    public bool Remove(Guid id)
    {
        lock (_lock)
        {
            var list = Load();
            var removed = list.RemoveAll(w => w.Id == id) > 0;
            if (removed)
            {
                Save(list);
            }

            return removed;
        }
    }

    /// <summary>Erfüllte Wünsche, deren Meldung diese Person noch nicht gesehen hat.</summary>
    public List<Wish> Unnotified(string userId)
    {
        lock (_lock)
        {
            return Load().Where(w => !w.IsOpen && w.Requesters.Any(r => r.UserId == userId && !r.Notified)).ToList();
        }
    }

    public void MarkNotified(string userId, IEnumerable<Guid> ids)
    {
        lock (_lock)
        {
            var set = ids.ToHashSet();
            var list = Load();
            var changed = false;
            foreach (var r in list.Where(w => set.Contains(w.Id)).SelectMany(w => w.Requesters).Where(r => r.UserId == userId && !r.Notified))
            {
                r.Notified = true;
                changed = true;
            }

            if (changed)
            {
                Save(list);
            }
        }
    }

    private List<Wish> Load()
    {
        if (_cache != null)
        {
            return _cache;   // Bibliotheks-Scans fragen oft – nicht jedes Mal die Datei lesen
        }

        if (!File.Exists(_file))
        {
            return _cache = new List<Wish>();
        }

        var list = JsonSerializer.Deserialize<List<Wish>>(File.ReadAllText(_file)) ?? new List<Wish>();

        // Migration v1.0 → v1.1: einzelner User → Requesters-Liste
        foreach (var w in list.Where(w => w.Requesters.Count == 0 && !string.IsNullOrEmpty(w.UserId)))
        {
            w.Requesters.Add(new Requester { UserId = w.UserId!, UserName = w.UserName ?? "?", Date = w.Created });
        }

        foreach (var w in list)
        {
            w.UserId = null;
            w.UserName = null;
            if (string.IsNullOrEmpty(w.Status))
            {
                w.Status = "open";
            }
        }

        return _cache = list;
    }

    private void Save(List<Wish> list)
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts));
        File.Move(tmp, _file, true);   // atomar ersetzen
        _cache = list;
    }
}
