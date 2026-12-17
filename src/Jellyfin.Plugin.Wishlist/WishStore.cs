using System.Text.Json;
using MediaBrowser.Common.Configuration;

namespace Jellyfin.Plugin.Wishlist;

public class Wish
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = "";
    public int? Year { get; set; }
    public string Type { get; set; } = "Film";          // "Film" oder "Serie"
    public string? TmdbId { get; set; }
    public string? ImageUrl { get; set; }
    public string UserId { get; set; } = "";
    public string UserName { get; set; } = "";
    public DateTime Created { get; set; } = DateTime.UtcNow;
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
            return Load();
        }
    }

    /// <summary>Fügt einen Wunsch hinzu. Gibt false zurück, wenn es ihn schon gibt.</summary>
    public bool Add(Wish wish, out Wish existing)
    {
        lock (_lock)
        {
            var list = Load();
            var dup = list.FirstOrDefault(w =>
                (!string.IsNullOrEmpty(wish.TmdbId) && w.TmdbId == wish.TmdbId && w.Type == wish.Type)
                || (string.Equals(w.Title, wish.Title, StringComparison.OrdinalIgnoreCase) && w.Year == wish.Year));
            if (dup != null)
            {
                existing = dup;
                return false;
            }

            list.Add(wish);
            Save(list);
            existing = wish;
            return true;
        }
    }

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

    private List<Wish> Load()
    {
        if (!File.Exists(_file))
        {
            return new List<Wish>();
        }

        return JsonSerializer.Deserialize<List<Wish>>(File.ReadAllText(_file)) ?? new List<Wish>();
    }

    private void Save(List<Wish> list)
    {
        var tmp = _file + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(list, JsonOpts));
        File.Move(tmp, _file, true);   // atomar ersetzen
    }
}
