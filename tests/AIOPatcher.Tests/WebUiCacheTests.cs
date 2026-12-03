using AIOPatcher.Server.Services;
using Microsoft.AspNetCore.Http;

namespace AIOPatcher.Tests;

/// <summary>
/// Browser-Cache der Oberfläche: index.html und die Oberflächen-Pfade immer gegenprüfen, damit nach einem Update nicht
/// die alte Oberfläche stehen bleibt; die Dateien mit Hash im Namen dürfen dagegen lange liegen.
/// </summary>
public sealed class WebUiCacheTests
{
    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/hosts")]
    [InlineData("/settings/integrations")]
    [InlineData("/favicon.ico")]
    public void InterfacePaths_AreAlwaysRevalidated(string path) =>
        Assert.Equal(WebUi.Revalidate, WebUi.CacheControlFor(new PathString(path)));

    [Theory]
    [InlineData("/assets/index-BbDVV4Re.js")]
    [InlineData("/assets/index-DjIK31if.css")]
    [InlineData("/Assets/jetbrains-mono-latin-400-normal-V6pRDFza.woff2")]
    public void HashedFiles_StayInTheBrowserCache(string path) =>
        Assert.Equal(WebUi.Immutable, WebUi.CacheControlFor(new PathString(path)));

    /// <summary>"no-store" wäre zu viel: mit Gegenprüfen genügt bei unveränderter Datei eine 304-Antwort.</summary>
    [Fact]
    public void Revalidate_DoesNotForbidTheCache() => Assert.DoesNotContain("no-store", WebUi.Revalidate);

    [Fact]
    public void Options_SetTheHeader()
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/assets/index-BbDVV4Re.js";
        var options = WebUi.StaticFiles();

        options.OnPrepareResponse(new Microsoft.AspNetCore.StaticFiles.StaticFileResponseContext(context, new Microsoft.Extensions.FileProviders.NotFoundFileInfo("x")));

        Assert.Equal(WebUi.Immutable, context.Response.Headers.CacheControl);
    }
}
