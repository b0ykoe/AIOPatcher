using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Ausliefern der Oberfläche aus wwwroot. Der Browser-Cache ist dabei das Entscheidende: ohne Cache-Control schätzt der
/// Browser selbst, wie lange eine Datei frisch bleibt, und zeigt nach einem Update die alte Oberfläche – deren
/// Asset-Dateien es nach dem Update nicht mehr gibt. Erst ein hartes Neuladen half.
/// </summary>
public static class WebUi
{
    /// <summary>Pfad der Dateien mit Hash im Namen (von Vite erzeugt): die ändern sich nie, nur ihr Name.</summary>
    private const string Assets = "/assets";

    /// <summary>Ein Jahr fest; "immutable" spart dem Browser auch das Gegenprüfen.</summary>
    public const string Immutable = "public, max-age=31536000, immutable";

    /// <summary>Immer gegenprüfen (nicht "no-store"): mit ETag antwortet der Server meist mit 304 ohne Inhalt.</summary>
    public const string Revalidate = "no-cache";

    /// <summary>Cache-Control für einen Pfad aus wwwroot.</summary>
    public static string CacheControlFor(PathString path) => path.StartsWithSegments(Assets) ? Immutable : Revalidate;

    /// <summary>Für <c>UseStaticFiles</c> und <c>MapFallbackToFile</c> (die Oberflächen-Pfade wie /hosts) gleichermaßen.</summary>
    public static StaticFileOptions StaticFiles() => new()
    {
        OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = CacheControlFor(ctx.Context.Request.Path),
    };
}
