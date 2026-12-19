using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Wishlist;

public record CollectionPart(string TmdbId, string Title, int? Year, DateTime? ReleaseDate, string? ImageUrl);

public record CollectionInfo(string TmdbId, string Name, List<CollectionPart> Parts);

/// <summary>
/// Lädt die Filme einer TMDB-Filmreihe („Collection“).
///  1. über Jellyfins eingebaute TMDB-Anbindung (kein eigener Key nötig) – per Reflection, da intern
///  2. sonst über einen optionalen eigenen TMDB-Key aus den Plugin-Einstellungen
/// Klappt beides nicht, werden Filmreihen einfach nicht angeboten.
/// </summary>
public class TmdbCollections
{
    private const string ImageBase = "https://image.tmdb.org/t/p/w185";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly IServiceProvider _services;
    private readonly ILogger<TmdbCollections> _log;
    private readonly object _probeLock = new();
    private bool _probed;
    private object? _client;
    private MethodInfo? _getCollection;

    public TmdbCollections(IServiceProvider services, ILogger<TmdbCollections> log)
    {
        _services = services;
        _log = log;
    }

    private static string? OwnKey => Plugin.Instance?.Configuration.TmdbApiKey?.Trim() is { Length: > 0 } k ? k : null;

    /// <summary>"jellyfin", "key" oder "none" – für die Einstellungsseite.</summary>
    public string Source => ProbeJellyfin() ? "jellyfin" : OwnKey != null ? "key" : "none";

    public bool Available => Source != "none";

    public async Task<CollectionInfo?> GetAsync(string tmdbId, CancellationToken ct)
    {
        if (!int.TryParse(tmdbId, out var id))
        {
            return null;
        }

        CollectionInfo? info = null;
        if (ProbeJellyfin())
        {
            info = await ViaJellyfinAsync(id, ct).ConfigureAwait(false);
        }

        if (info == null && OwnKey is { } key)
        {
            info = await ViaApiKeyAsync(id, key, ct).ConfigureAwait(false);
        }

        if (info == null)
        {
            return null;
        }

        // Nur erschienene Filme, chronologisch
        var today = DateTime.UtcNow.Date;
        var parts = info.Parts
            .Where(p => p.ReleaseDate != null && p.ReleaseDate.Value.Date <= today)
            .OrderBy(p => p.ReleaseDate)
            .ToList();
        return info with { Parts = parts };
    }

    // ---------- 1. Jellyfins eingebaute TMDB-Anbindung ----------

    private bool ProbeJellyfin()
    {
        lock (_probeLock)
        {
            if (_probed)
            {
                return _getCollection != null;
            }

            _probed = true;
            try
            {
                var type = AppDomain.CurrentDomain.GetAssemblies()
                    .SelectMany(SafeTypes)
                    .FirstOrDefault(t => t.Name == "TmdbClientManager");
                if (type == null)
                {
                    _log.LogInformation("Wunschliste: Jellyfins TMDB-Anbindung nicht gefunden – Filmreihen nur mit eigenem Key");
                    return false;
                }

                _client = _services.GetService(type) ?? ActivatorUtilities.CreateInstance(_services, type);
                _getCollection = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                    .FirstOrDefault(m => m.Name == "GetCollectionAsync");
                _log.LogInformation("Wunschliste: Filmreihen über Jellyfins TMDB-Anbindung {State}", _getCollection != null ? "aktiv" : "nicht verfügbar");
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Wunschliste: Jellyfins TMDB-Anbindung nicht nutzbar");
                _client = null;
                _getCollection = null;
            }

            return _getCollection != null;
        }
    }

    private async Task<CollectionInfo?> ViaJellyfinAsync(int id, CancellationToken ct)
    {
        try
        {
            // Argumente anhand von Typ und Name zusammenstellen – die Signatur unterscheidet sich je nach Jellyfin-Version
            var args = _getCollection!.GetParameters().Select(p =>
                p.ParameterType == typeof(int) ? (object?)id
                : p.ParameterType == typeof(CancellationToken) ? ct
                : p.ParameterType == typeof(string)
                    ? (p.Name ?? "").Contains("image", StringComparison.OrdinalIgnoreCase) ? "de,en,null"
                    : (p.Name ?? "").Contains("country", StringComparison.OrdinalIgnoreCase) ? "CH"
                    : "de"
                : p.HasDefaultValue ? p.DefaultValue
                : null).ToArray();

            if (_getCollection.Invoke(_client, args) is not Task task)
            {
                return null;
            }

            await task.ConfigureAwait(false);
            var result = task.GetType().GetProperty("Result")?.GetValue(task);
            if (result == null)
            {
                return null;
            }

            var parts = new List<CollectionPart>();
            if (Prop(result, "Parts") is IEnumerable list)
            {
                foreach (var p in list)
                {
                    var release = Prop(p, "ReleaseDate") as DateTime?;
                    var poster = Prop(p, "PosterPath") as string;
                    parts.Add(new CollectionPart(
                        Convert.ToString(Prop(p, "Id")) ?? "",
                        (Prop(p, "Title") as string) ?? "?",
                        release?.Year,
                        release,
                        string.IsNullOrEmpty(poster) ? null : ImageBase + poster));
                }
            }

            return new CollectionInfo(id.ToString(), (Prop(result, "Name") as string) ?? "Filmreihe", parts);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Wunschliste: Filmreihe {Id} über Jellyfin nicht ladbar", id);
            return null;
        }
    }

    // ---------- 2. Eigener TMDB-Key ----------

    private async Task<CollectionInfo?> ViaApiKeyAsync(int id, string key, CancellationToken ct)
    {
        try
        {
            var url = $"https://api.themoviedb.org/3/collection/{id}?api_key={Uri.EscapeDataString(key)}&language=de-CH";
            using var doc = JsonDocument.Parse(await Http.GetStringAsync(url, ct).ConfigureAwait(false));
            var root = doc.RootElement;
            var parts = new List<CollectionPart>();
            if (root.TryGetProperty("parts", out var arr))
            {
                foreach (var p in arr.EnumerateArray())
                {
                    DateTime? release = p.TryGetProperty("release_date", out var rd) && DateTime.TryParse(rd.GetString(), out var d) ? d : null;
                    var poster = p.TryGetProperty("poster_path", out var pp) ? pp.GetString() : null;
                    parts.Add(new CollectionPart(
                        p.GetProperty("id").GetInt32().ToString(),
                        p.TryGetProperty("title", out var t) ? t.GetString() ?? "?" : "?",
                        release?.Year,
                        release,
                        string.IsNullOrEmpty(poster) ? null : ImageBase + poster));
                }
            }

            var name = root.TryGetProperty("name", out var n) ? n.GetString() : null;
            return new CollectionInfo(id.ToString(), name ?? "Filmreihe", parts);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Wunschliste: Filmreihe {Id} über eigenen TMDB-Key nicht ladbar", id);
            return null;
        }
    }

    // ---------- Helfer ----------

    private static object? Prop(object o, string name) => o.GetType().GetProperty(name)?.GetValue(o);

    private static IEnumerable<Type> SafeTypes(Assembly a)
    {
        try
        {
            return a.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.OfType<Type>();
        }
        catch
        {
            return Array.Empty<Type>();
        }
    }
}
