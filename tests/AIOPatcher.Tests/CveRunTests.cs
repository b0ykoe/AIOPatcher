using System.Net;
using System.Text;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services;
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

    /// <summary>
    /// Eine Luecke kann allein im Image eines laufenden Containers stecken. Dann darf weder die CVE-Seite noch die
    /// Sicherheitsseite Entwarnung geben, nur weil der Host selbst sauber ist.
    /// </summary>
    [Fact]
    public async Task ContainerImage_ShowsUpOnTheCvePage_EvenWhenNoHostPackageMatches()
    {
        L.Use("en");
        var host = new ManagedHost
        {
            Site = new Site { Name = "Homelab" }, Name = "docker1", Hostname = "docker1", CertificateThumbprint = "a",
            CertificateExpiresAt = DateTime.UtcNow.AddYears(2), OsFamily = OsFamily.Linux,
        };
        _db.Hosts.Add(host);
        _db.Containers.Add(new ContainerInfo
        {
            Host = host, Name = "npm", Image = "jc21/nginx-proxy-manager:latest", Reference = "docker.io/jc21/nginx-proxy-manager:latest",
            ImageId = "sha256:npm", LocalDigest = "sha256:old", State = "running", Recreate = RecreateState.Ok,
        });
        _db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/jc21/nginx-proxy-manager:latest", RemoteDigest = "sha256:new", CheckedAt = DateTime.UtcNow });
        _db.ImageVulnerabilities.Add(new ImageVulnerability
        {
            ImageId = "sha256:npm", CveId = "CVE-2026-111497", Package = "nodejs", InstalledVersion = "26.13.1-1nodesource1", FoundAt = DateTime.UtcNow,
        });
        _db.CveInfos.Add(new CveInfo { Id = "CVE-2026-111497", IsKev = true, KevName = "Node.js", Epss = 1.0 });
        await _db.SaveChangesAsync();

        // CVE-Seite: der Container steht da, mit dem Hinweis, dass ein neueres Image bereitliegt
        var containers = await CveLookupService.AffectedContainersAsync("CVE-2026-111497", _db, CancellationToken.None);
        var npm = Assert.Single(containers);
        Assert.Equal(("npm", "docker1", "nodejs 26.13.1-1nodesource1"), (npm.Name, npm.HostName, npm.Package));
        Assert.True(npm.Update);
        Assert.True(npm.Running);

        // Sicherheitsseite: die CVE taucht ueberhaupt auf, obwohl kein Host-Paket betroffen ist
        var list = await VulnerabilityEndpoints.ListAsync(null, _db, new CveService(null!, new StubFactory(new StubHandler(Respond)), new AIOPatcherOptions(),
            new Notifier(), NullLogger<CveService>.Instance), CancellationToken.None);
        var row = Assert.Single(list, v => v.Cve == "CVE-2026-111497");
        Assert.Empty(row.Hosts);
        Assert.Equal("npm", Assert.Single(row.Containers).Name);
        Assert.True(row.IsKev);
        Assert.False(row.Acknowledged); // nichts akzeptiert: die Zeile bleibt rot
    }

    /// <summary>
    /// "Container aktualisieren" auf der Sicherheitsseite: je betroffenem Host ein Job, aber nur fuer Container,
    /// die sich wirklich aktualisieren lassen - und nie zwei Jobs auf demselben Host.
    /// </summary>
    [Fact]
    public async Task UpdateContainers_QueuesOneJobPerHost_ForTheAffectedOnes()
    {
        L.Use("en");
        var site = new Site { Name = "Homelab" };
        ManagedHost Host(string name) => new()
        {
            Site = site, Name = name, Hostname = name, CertificateThumbprint = name, CertificateExpiresAt = DateTime.UtcNow.AddYears(2),
            OsFamily = OsFamily.Linux,
            ReportedModules = System.Text.Json.JsonSerializer.Serialize(new List<ModuleInfo>
            {
                new(AgentModules.Docker, true, false, [ModuleActions.Inventory, ModuleActions.AppUpdate, ModuleActions.AppUpdateMany]),
            }, AIOPatcher.Server.Services.Modules.ModuleJsonContext.Default.ListModuleInfo),
        };

        var docker1 = Host("docker1");
        var docker2 = Host("docker2");
        _db.Hosts.AddRange(docker1, docker2);
        ContainerInfo Container(ManagedHost host, string name, string image, string? localDigest, string? project) => new()
        {
            Host = host, Name = name, Image = image, Reference = "docker.io/library/" + image, ImageId = "sha256:" + name,
            LocalDigest = localDigest, State = "running", ComposeProject = project, ComposeService = name,
            ComposeFiles = project is null ? null : "/opt/stacks/" + project + "/docker-compose.yml", ComposeFilesFound = project is not null,
        };

        _db.Containers.AddRange(
            Container(docker1, "shlink", "shlink:latest", "sha256:old", "shlink"),       // neues Image da -> wird aktualisiert
            Container(docker1, "handmade", "handmade:latest", null, null),               // kein Compose, kein Digest -> nicht aktualisierbar
            Container(docker2, "h5ai", "h5ai:latest", "sha256:old", "h5ai"));
        _db.ImageChecks.AddRange(
            new ImageCheck { Reference = "docker.io/library/shlink:latest", RemoteDigest = "sha256:new", CheckedAt = DateTime.UtcNow },
            new ImageCheck { Reference = "docker.io/library/handmade:latest", RemoteDigest = "sha256:new", CheckedAt = DateTime.UtcNow },
            new ImageCheck { Reference = "docker.io/library/h5ai:latest", RemoteDigest = "sha256:new", CheckedAt = DateTime.UtcNow });
        _db.ImageVulnerabilities.AddRange(
            new ImageVulnerability { ImageId = "sha256:shlink", CveId = "CVE-2023-44487", Package = "nghttp2", FoundAt = DateTime.UtcNow },
            new ImageVulnerability { ImageId = "sha256:handmade", CveId = "CVE-2023-44487", Package = "nghttp2", FoundAt = DateTime.UtcNow },
            new ImageVulnerability { ImageId = "sha256:h5ai", CveId = "CVE-2023-44487", Package = "nghttp2", FoundAt = DateTime.UtcNow });
        await _db.SaveChangesAsync();

        // Container-Updates sind ab Werk aus; ohne den Schalter gilt kein Container als aktualisierbar.
        var features = new FeatureFlags(new AIOPatcherOptions());
        await features.SetAsync(_db, Feature.AppUpdates, true, "admin:tester", CancellationToken.None);
        var result = await VulnerabilityEndpoints.UpdateContainersCoreAsync(_db, "CVE-2023-44487", null, "admin:tester", features, null, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(2, result.Jobs.Count); // je Host einer
        Assert.Equal(["shlink"], result.Jobs.Single(j => j.HostName == "docker1").Containers); // der selbst gebaute bleibt aussen vor
        Assert.Equal(["h5ai"], result.Jobs.Single(j => j.HostName == "docker2").Containers);
        Assert.All(await _db.Jobs.ToListAsync(), j => Assert.Equal(JobType.ContainerUpdate, j.Type));

        // Zweiter Anlauf: Auf beiden Hosts laeuft schon ein Job, also nichts Neues.
        var again = await VulnerabilityEndpoints.UpdateContainersCoreAsync(_db, "CVE-2023-44487", null, "admin:tester", features, null, CancellationToken.None);
        Assert.Empty(again!.Jobs);
        Assert.Equal(2, again.Skipped.Count);
        Assert.All(again.Skipped, s => Assert.Equal(JobPlanner.AlreadyQueued, s.Reason));
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
