using System.Text;
using System.Text.Json.Nodes;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Server.Services.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

/// <summary>
/// Einstufung von Debian: OSV sagt nur „für diese Version offen“, nicht ob Debian die Lücke je anfassen wird.
/// Der Security Tracker sagt es („unimportant“), kommt aber nur als ein großes JSON – also im Strom lesen und nur
/// die Paare behalten, die überall als unwichtig gelten.
/// </summary>
public sealed class DebianTrackerTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public DebianTrackerTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    /// <summary>Aufbau wie beim echten Tracker: Quellpaket → CVE → Releases mit Status und Einstufung.</summary>
    private const string Sample = """
        {
          "linux": {
            "CVE-2004-0230": {
              "description": "TCP RST, uralt",
              "releases": {
                "bookworm": { "status": "open", "repositories": { "bookworm": "6.1.176-1" }, "urgency": "unimportant" },
                "trixie": { "status": "open", "repositories": { "trixie": "6.12.117-1" }, "urgency": "unimportant" }
              }
            },
            "CVE-2026-50000": {
              "releases": { "trixie": { "status": "open", "urgency": "high" } }
            }
          },
          "openssh": {
            "CVE-2026-106552": {
              "releases": {
                "bookworm": { "status": "open", "urgency": "not yet assigned", "nodsa": "Minor issue" },
                "trixie": { "status": "resolved", "fixed_version": "1:10.6p2-1", "urgency": "not yet assigned" }
              }
            },
            "CVE-2019-6110": {
              "releases": { "trixie": { "status": "open", "urgency": "unimportant" } }
            },
            "CVE-2000-0001": { "releases": {} }
          }
        }
        """;

    [Theory]
    [InlineData(16)] // winziger Puffer: jeder Eintrag wird über mehrere Blöcke zusammengesetzt
    [InlineData(1 << 20)]
    public void Reader_WalksEveryEntry_EvenAcrossBufferBoundaries(int bufferSize)
    {
        var seen = new List<(string Source, string Cve, bool Unimportant)>();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Sample));

        var count = DebianTrackerReader.Read(stream, (source, cve, entry) => seen.Add((source, cve, DebianTracker.IsUnimportant(entry))), bufferSize);

        Assert.Equal(5, count);
        Assert.Equal(["CVE-2004-0230", "CVE-2026-50000", "CVE-2026-106552", "CVE-2019-6110", "CVE-2000-0001"], seen.Select(s => s.Cve));
        Assert.Equal(["linux", "linux", "openssh", "openssh", "openssh"], seen.Select(s => s.Source));

        // Nur was in jedem Release unwichtig ist, wird später ausgeblendet.
        Assert.Equal([("linux", "CVE-2004-0230"), ("openssh", "CVE-2019-6110")], seen.Where(s => s.Unimportant).Select(s => (s.Source, s.Cve)));
    }

    [Fact]
    public void Unimportant_NeedsEveryRatedRelease()
    {
        Assert.True(Rate("""{ "releases": { "a": { "urgency": "unimportant" }, "b": { "urgency": "unimportant" } } }"""));
        Assert.False(Rate("""{ "releases": { "a": { "urgency": "unimportant" }, "b": { "urgency": "high" } } }"""));
        Assert.False(Rate("""{ "releases": { "a": { "urgency": "not yet assigned" } } }"""));
        Assert.False(Rate("""{ "releases": { } }""")); // keine Einstufung = keine Entwarnung
        Assert.False(Rate("""{ "description": "ohne releases" }"""));

        // Releases ohne eigene Einstufung zählen nicht gegen das Urteil der anderen.
        Assert.True(Rate("""{ "releases": { "a": { "urgency": "unimportant" }, "b": { "status": "open" } } }"""));

        static bool Rate(string json) => DebianTracker.IsUnimportant((JsonObject)JsonNode.Parse(json)!);
    }

    [Fact]
    public async Task SecurityList_MarksWhatDebianCallsUnimportant_ButNeverHidesKev()
    {
        var host = new ManagedHost
        {
            Site = new Site { Name = "Homelab" }, Name = "deb1", Hostname = "deb1", CertificateThumbprint = "a",
            CertificateExpiresAt = DateTime.UtcNow.AddYears(2), OsFamily = OsFamily.Linux, OsName = "Debian GNU/Linux 13", OsVersion = "13",
        };
        _db.Hosts.Add(host);
        _db.HostVulnerabilities.AddRange(
            new HostVulnerability { Host = host, CveId = "CVE-2004-0230", Package = "linux", InstalledVersion = "6.12.117-1", FoundAt = DateTime.UtcNow, DebianBuild = true },
            new HostVulnerability { Host = host, CveId = "CVE-2026-123158", Package = "openssh", InstalledVersion = "1:10.0p1-7", FoundAt = DateTime.UtcNow, DebianBuild = true },
            new HostVulnerability { Host = host, CveId = "CVE-2019-6110", Package = "openssh", InstalledVersion = "1:9.9-1vendor1", FoundAt = DateTime.UtcNow },
            new HostVulnerability { Host = host, CveId = "CVE-2026-50000", Package = "linux", InstalledVersion = "6.12.117-1", FoundAt = DateTime.UtcNow });
        _db.DebianUrgencies.AddRange(
            new DebianCveUrgency { Source = "linux", CveId = "CVE-2004-0230", Urgency = "unimportant" },
            new DebianCveUrgency { Source = "openssh", CveId = "CVE-2026-123158", Urgency = "unimportant" },
            new DebianCveUrgency { Source = "openssh", CveId = "CVE-2019-6110", Urgency = "unimportant" });
        _db.CveInfos.Add(new CveInfo { Id = "CVE-2026-123158", IsKev = true, KevName = "OpenSSH" });
        await _db.SaveChangesAsync();

        var list = await VulnerabilityEndpoints.ListAsync(null, _db, Cves(), CancellationToken.None);

        Assert.True(Row(list, "CVE-2004-0230").Unimportant); // Debian: unwichtig → Dashboard blendet sie aus
        Assert.False(Row(list, "CVE-2026-50000").Unimportant); // nicht eingestuft → bleibt stehen
        Assert.False(Row(list, "CVE-2019-6110").Unimportant); // Paket aus fremder Quelle → Debians Urteil gilt dafür nicht
        var kev = Row(list, "CVE-2026-123158");
        Assert.True(kev.Unimportant); // Urteil wird gezeigt …
        Assert.True(kev.IsKev); // … die Zeile selbst blendet das Dashboard aber nie aus
    }

    [Fact]
    public async Task FixableVulnerability_IsNeverMarkedUnimportant()
    {
        var host = new ManagedHost
        {
            Site = new Site { Name = "Homelab" }, Name = "deb2", Hostname = "deb2", CertificateThumbprint = "a",
            CertificateExpiresAt = DateTime.UtcNow.AddYears(2), OsFamily = OsFamily.Linux,
        };
        _db.Hosts.Add(host);
        _db.PendingUpdates.Add(new PendingUpdate { Host = host, Name = "openssh-server", SourcePackage = "openssh", Cves = "CVE-2019-6110" });
        _db.HostVulnerabilities.Add(new HostVulnerability { Host = host, CveId = "CVE-2019-6110", Package = "openssh", InstalledVersion = "1:9.2", FoundAt = DateTime.UtcNow });
        _db.DebianUrgencies.Add(new DebianCveUrgency { Source = "openssh", CveId = "CVE-2019-6110", Urgency = "unimportant" });
        await _db.SaveChangesAsync();

        // Es liegt ein Update bereit: Dann ist die Zeile eine Aufgabe, kein Rauschen.
        var row = Row(await VulnerabilityEndpoints.ListAsync(null, _db, Cves(), CancellationToken.None), "CVE-2019-6110");
        Assert.True(row.FixAvailable);
        Assert.False(row.Unimportant);
    }

    private static VulnerabilityEndpoints.VulnerabilityDto Row(List<VulnerabilityEndpoints.VulnerabilityDto> list, string cve) =>
        Assert.Single(list, v => v.Cve == cve);

    private static CveService Cves() =>
        new(null!, new StubFactory(), new AIOPatcherOptions(), new Notifier(), NullLogger<CveService>.Instance);

    private sealed class StubFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
