using System.Net;
using System.Text;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Server.Services.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

/// <summary>
/// Ein Durchlauf der CVE-Zuordnung darf nicht an einer einzelnen Quelle scheitern: CISA sperrt manche Server
/// aus (HTTP 403), trotzdem müssen die Updates ihre CVEs von OSV bekommen.
/// </summary>
public sealed class CveRunTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public CveRunTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
    }

    private sealed class StubHandler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            Requests.Add(url);
            return Task.FromResult(respond(url));
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Respond(string url) => url switch
    {
        _ when url.Contains("cisa.gov") => new HttpResponseMessage(HttpStatusCode.Forbidden),
        _ when url.Contains("kev-data") => Json("""
            { "vulnerabilities": [ { "cveID": "CVE-2024-3094", "vendorProject": "XZ", "product": "xz-utils", "vulnerabilityName": "Backdoor", "dateAdded": "2024-04-01", "knownRansomwareCampaignUse": "Unknown" } ] }
            """),
        _ when url.Contains("querybatch") => Json("""
            { "results": [ { "vulns": [ { "id": "UBUNTU-CVE-2024-3094" } ] }, { "vulns": [] } ] }
            """),
        _ when url.Contains("first.org") => Json("""{ "data": [] }"""),
        _ => new HttpResponseMessage(HttpStatusCode.Forbidden), // EPSS-Gesamttabelle, MSRC …
    };

    private async Task<PendingUpdate> ArrangeAsync()
    {
        var host = new ManagedHost
        {
            Site = new Site { Name = "Homelab" },
            Name = "l2",
            Hostname = "l2",
            CertificateThumbprint = "a",
            OsFamily = OsFamily.Linux,
            OsName = "Ubuntu 22.04.4 LTS",
            OsVersion = "22.04",
        };
        _db.Hosts.Add(host);
        var update = new PendingUpdate
        {
            Host = host,
            Name = "libssl3",
            SourcePackage = "openssl",
            CurrentVersion = "3.0.2-0ubuntu1.15",
            AvailableVersion = "3.0.2-0ubuntu1.18",
            Classification = "Ubuntu:22.04/jammy-updates, Ubuntu:22.04/jammy-security",
            IsSecurity = true,
        };
        _db.PendingUpdates.Add(update);
        await _db.SaveChangesAsync();
        return update;
    }

    [Fact]
    public async Task RunOnce_KevBlocked_UpdatesStillGetTheirCves()
    {
        var update = await ArrangeAsync();
        var handler = new StubHandler(url => url.Contains("kev-data") ? new HttpResponseMessage(HttpStatusCode.Forbidden) : Respond(url));
        var service = new CveService(null!, new StubFactory(handler), new AIOPatcherOptions(), new Notifier(), NullLogger<CveService>.Instance);

        await service.RunOnceAsync(_db, CancellationToken.None);

        await _db.Entry(update).ReloadAsync();
        Assert.Equal("CVE-2024-3094", update.Cves);
        Assert.NotNull(update.CveCheckedAt);
    }

    [Fact]
    public async Task RunOnce_CisaBlocked_TakesKevFromTheMirror()
    {
        await ArrangeAsync();
        var handler = new StubHandler(Respond);
        var service = new CveService(null!, new StubFactory(handler), new AIOPatcherOptions(), new Notifier(), NullLogger<CveService>.Instance);

        await service.RunOnceAsync(_db, CancellationToken.None);

        Assert.Contains(handler.Requests, u => u.Contains("cisa.gov"));
        var info = await _db.CveInfos.SingleAsync(c => c.Id == "CVE-2024-3094");
        Assert.True(info.IsKev);
        var update = await _db.PendingUpdates.SingleAsync();
        Assert.True(update.IsKev); // KEV-Treffer landet am Update
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
