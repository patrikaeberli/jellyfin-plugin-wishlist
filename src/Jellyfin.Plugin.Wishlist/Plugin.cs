using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Wishlist;

/// <summary>Einstiegspunkt: Jellyfin findet diese Klasse beim Start und lädt das Plugin.</summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Wunschliste";

    // Eindeutige ID des Plugins – nie ändern, sonst sieht Jellyfin es als neues Plugin
    public override Guid Id => Guid.Parse("2c9df1b6-0789-41b4-8a7f-293af9129f1f");

    public override string Description => "Kachel „Wunschliste“: Filme, Serien und ganze Filmreihen wünschen, mit Vorschlägen aus den Metadaten-Datenbanken.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        yield return new PluginPageInfo
        {
            Name = Name,
            // Eigener Eintrag links im Dashboard unter „Plugins“ (wie beim Intro Skipper)
            EnableInMainMenu = true,
            MenuIcon = "playlist_add",
            EmbeddedResourcePath = "Jellyfin.Plugin.Wishlist.Configuration.configPage.html",
        };
    }
}

/// <summary>Einstellungen (Dashboard → Plugins → Wunschliste).</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Optional. Nur nötig, falls Filmreihen nicht über Jellyfins eingebaute TMDB-Anbindung geladen werden können.
    /// Kostenlos unter themoviedb.org → Einstellungen → API (v3-Key).
    /// </summary>
    public string? TmdbApiKey { get; set; }
}
