using System.Text;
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
/// Fügt beim Ausliefern von /web/index.html ein &lt;script&gt;-Tag ein.
/// Die Datei auf der Disk wird NICHT verändert (keine Rechteprobleme, überlebt Updates).
/// </summary>
public class ScriptInjectionMiddleware
{
    // Relativ zu /web/ → funktioniert auch mit Base-URL (z.B. /jellyfin/web/)
    private const string Tag = "<script defer src=\"../Wishlist/script.js\"></script>";
    private readonly RequestDelegate _next;

    public ScriptInjectionMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext ctx)
    {
        var path = ctx.Request.Path.Value ?? "";
        var isIndex = path.EndsWith("/web/index.html", StringComparison.OrdinalIgnoreCase)
                      || path.EndsWith("/web/", StringComparison.OrdinalIgnoreCase);
        if (!isIndex || !HttpMethods.IsGet(ctx.Request.Method))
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
        var isHtml = ctx.Response.ContentType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) ?? false;
        if (ctx.Response.StatusCode != 200 || !isHtml)
        {
            await buffer.CopyToAsync(original);
            return;
        }

        var html = await new StreamReader(buffer, Encoding.UTF8).ReadToEndAsync();
        if (!html.Contains(Tag, StringComparison.Ordinal))
        {
            html = html.Replace("</head>", Tag + "</head>", StringComparison.OrdinalIgnoreCase);
        }

        var bytes = Encoding.UTF8.GetBytes(html);
        ctx.Response.Headers.Remove("ETag");
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.ContentLength = bytes.Length;
        await original.WriteAsync(bytes);
    }
}
