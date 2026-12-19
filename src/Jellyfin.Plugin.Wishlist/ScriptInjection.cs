using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Wishlist;

/// <summary>Meldet die Dienste des Plugins bei Jellyfin an (wird beim Serverstart aufgerufen).</summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<WishStore>();
        services.AddSingleton<LibraryLookup>();
        services.AddSingleton<TmdbCollections>();
        // Ein Objekt für beides: Hintergrunddienst (Auto-Erfüllen) und vom Controller nutzbar (✓ Erfüllt)
        services.AddSingleton<WishFulfiller>();
        services.AddHostedService(sp => sp.GetRequiredService<WishFulfiller>());
        services.AddTransient<IStartupFilter, ScriptInjectionStartupFilter>();
    }
}

/// <summary>Hängt die Middleware ganz vorne in die Request-Pipeline von Jellyfin.</summary>
public class ScriptInjectionStartupFilter : IStartupFilter
{
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.UseMiddleware<ScriptInjectionMiddleware>();
        next(app);
    };
}

/// <summary>
/// Passt zwei Dateien von jellyfin-web beim Ausliefern an (auf der Disk bleibt alles unverändert):
///  - /web/index.html  → &lt;script&gt;-Tag für das Wunschlisten-Script
///  - /web/config.json → Menüeintrag „Wunschliste“ im Seitenmenü (offizielle Jellyfin-Funktion „menuLinks“,
///    so muss das Script nichts in Reacts Menü einfügen)
/// </summary>
public class ScriptInjectionMiddleware
{
    // Relativ zu /web/ → funktioniert auch mit Base-URL (z.B. /jellyfin/web/)
    private const string Tag = "<script defer src=\"../Wishlist/script.js\"></script>";

    // Das Script fängt Klicks auf diesen Link ab und öffnet die Wunschliste
    public const string MenuUrl = "#/home?wunschliste=1";

    private readonly RequestDelegate _next;

    public ScriptInjectionMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        var isIndex = path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
                      || path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase);
        var isConfig = path.EndsWith("/web/config.json", StringComparison.OrdinalIgnoreCase);
        if ((!isIndex && !isConfig) || !HttpMethods.IsGet(ctx.Request.Method))
        {
            await _next(ctx);
            return;
        }

        // Unkomprimiert und ohne 304-Cache, damit wir den Text bearbeiten können
        ctx.Request.Headers.Remove("Accept-Encoding");
        ctx.Request.Headers.Remove("If-None-Match");
        ctx.Request.Headers.Remove("If-Modified-Since");

        var original = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try
        {
            await _next(ctx);
        }
        finally
        {
            ctx.Response.Body = original;
        }

        buffer.Position = 0;
        var type = ctx.Response.ContentType ?? "";
        var ok = ctx.Response.StatusCode == 200
                 && (isIndex ? type.Contains("text/html", StringComparison.OrdinalIgnoreCase) : true);
        if (!ok)
        {
            await buffer.CopyToAsync(original);
            return;
        }

        var text = await new StreamReader(buffer, Encoding.UTF8).ReadToEndAsync();
        text = isIndex ? PatchIndex(text) : PatchConfig(text);

        var bytes = Encoding.UTF8.GetBytes(text);
        ctx.Response.Headers.Remove("ETag");
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes);
    }

    private static string PatchIndex(string html)
        => html.Contains(Tag, StringComparison.Ordinal)
            ? html
            : html.Replace("</head>", Tag + "</head>", StringComparison.OrdinalIgnoreCase);

    private static string PatchConfig(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root)
            {
                return json;
            }

            if (root["menuLinks"] is not JsonArray links)
            {
                links = new JsonArray();
                root["menuLinks"] = links;
            }

            if (!links.Any(l => (string?)l?["url"] == MenuUrl))
            {
                links.Add(new JsonObject { ["name"] = "Wunschliste", ["icon"] = "playlist_add", ["url"] = MenuUrl });
            }

            return root.ToJsonString();
        }
        catch (JsonException)
        {
            return json;   // unbekanntes Format → unverändert lassen
        }
    }
}
