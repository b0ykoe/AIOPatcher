using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Server.Services.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>Ein Update-Stand je Host: Startseite, Host-Liste, Berichte und Sicherheitsseite müssen dieselben Zahlen zeigen.</summary>
public sealed class HostUpdatesTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Home" };
    private readonly ManagedHost _host;
    private readonly DateTime _now = DateTime.UtcNow;

    public HostUpdatesTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _host = Host("web01");
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task EveryView_ShowsTheSameNumbers()
    {
        Update("curl");
        Update("openssl", security: true, cves: "CVE-2026-1000");
        Update("linux-image", security: true, days: 40);
        Hold("linux-image*");
        Program("Example.Editor", "2.0");
        Program("Example.Viewer", null);
        Container("web", "running", "CVE-2026-2000", newImage: true);
        Kev("CVE-2026-1000", "CVE-2026-2000");
        await _db.SaveChangesAsync();

        var state = (await HostUpdates.LoadAsync(_db, [_host.Id], _now, default))[_host.Id];
        Assert.Equal((2, 1, 1, 1, 1, 1, 1), (state.System, state.Security, state.Held, state.HeldSecurity, state.Containers, state.Programs, state.KevUpdates));
        Assert.Equal(["CVE-2026-1000", "CVE-2026-2000"], state.KevCves.Order());

        var summary = Assert.Single(await Summaries());
        Assert.Equal((2, 1, 1, 1, 1, 1, 1, 2), (summary.PendingUpdates, summary.SecurityUpdates, summary.HeldUpdates, summary.HeldSecurityUpdates,
            summary.ContainerUpdates, summary.ProgramUpdates, summary.KevUpdates, summary.KevCves));

        var overview = await Overview();
        Assert.Equal((2, 1, 1, 1, 1, 1, 2), (overview.PendingUpdates, overview.SecurityUpdates, overview.HeldUpdates, overview.ContainerUpdates,
            overview.ProgramUpdates, overview.KevHosts, overview.KevCves));

        var report = await Report();
        var row = Assert.Single(report.Hosts);
        Assert.Equal((2, 1, 1, 1, 1, 2, 2), (row.PendingUpdates, row.SecurityUpdates, row.HeldUpdates, row.ContainerUpdates, row.ProgramUpdates, row.KevCves, report.Summary.KevCves));
        Assert.Equal(40, row.OldestSecurityDays); // zurückgehalten, aber das Risiko altert weiter
        Assert.False(row.Compliant);
    }

    /// <summary>KEV wie auf der Sicherheitsseite: Container und Lücken ohne Update zählen, Akzeptiertes und Gestopptes nicht.</summary>
    [Fact]
    public async Task Kev_CountsWhatTheSecurityPageCounts()
    {
        var other = Host("db01");
        Update("openssl", security: true, cves: "CVE-2026-1000,CVE-2026-9999");
        _db.HostVulnerabilities.Add(new HostVulnerability { Host = other, CveId = "CVE-2026-3000", Package = "foo", InstalledVersion = "1" });
        _db.HostVulnerabilities.Add(new HostVulnerability { Host = other, CveId = "CVE-2026-1000", Package = "openssl", InstalledVersion = "1" });
        Container("web", "running", "CVE-2026-2000");
        Container("old", "exited", "CVE-2026-4000");
        Container("plain", "running", "CVE-2026-8888");
        Kev("CVE-2026-1000", "CVE-2026-2000", "CVE-2026-3000", "CVE-2026-4000");
        await _db.SaveChangesAsync();

        var overview = await Overview();
        Assert.Equal((3, 2), (overview.KevCves, overview.KevHosts));
        Assert.Equal(OnSecurityPage(await VulnerabilityEndpoints.ListAsync(null, _db, null, default)), overview.KevCves);
        Assert.Equal([2, 2], (await Summaries()).Select(s => s.KevCves)); // openssl zählt auf jedem Host, gesamt nur einmal
        Assert.Equal([0, 1], (await Summaries()).OrderBy(s => s.Name).Select(s => s.KevUpdates));

        // Akzeptiert: auf einem Host bleibt die Lücke woanders offen, überall akzeptiert verschwindet sie ganz
        _db.VulnerabilityAcks.Add(new VulnerabilityAck { CveId = "CVE-2026-1000", HostId = _host.Id, CreatedBy = "test", CreatedAt = _now });
        _db.VulnerabilityAcks.Add(new VulnerabilityAck { CveId = "CVE-2026-2000", CreatedBy = "test", CreatedAt = _now });
        await _db.SaveChangesAsync();
        overview = await Overview();
        Assert.Equal((2, 1), (overview.KevCves, overview.KevHosts));
        Assert.Equal(OnSecurityPage(await VulnerabilityEndpoints.ListAsync(null, _db, null, default)), overview.KevCves);
        var web = (await Summaries()).Single(s => s.Name == "web01");
        Assert.Equal((0, 0), (web.KevCves, web.KevUpdates));
        Assert.True((await Report()).Hosts.Single(h => h.Host == "web01").Compliant);

        // Abgelaufene Freigabe zählt nicht mehr
        foreach (var ack in _db.VulnerabilityAcks)
        {
            ack.ExpiresAt = _now.AddDays(-1);
        }

        await _db.SaveChangesAsync();
        Assert.Equal(3, (await Overview()).KevCves);

        static int OnSecurityPage(IEnumerable<VulnerabilityEndpoints.VulnerabilityDto> list) => list.Count(v => v.IsKev && !v.Acknowledged && !v.Inactive);
    }

    [Fact]
    public async Task Holds_ApplyToTheirScopeOnly_AndExpire()
    {
        var other = Host("db01");
        _db.PendingUpdates.Add(new PendingUpdate { Host = other, Name = "curl", FirstSeenAt = _now });
        Update("curl");
        _db.PackageHolds.Add(new PackageHold { Pattern = "curl", HostId = _host.Id, CreatedBy = "test" });
        _db.PackageHolds.Add(new PackageHold { Pattern = "*", ExpiresAt = _now.AddDays(-1), CreatedBy = "test" });
        await _db.SaveChangesAsync();
        Assert.Equal([("db01", 1, 0), ("web01", 0, 1)], (await Summaries()).Select(s => (s.Name, s.PendingUpdates, s.HeldUpdates)).Order());
    }

    /// <summary>Ein Plan startet keinen Job, der nur Zurückgehaltenes vorfände.</summary>
    [Fact]
    public async Task Plans_IgnoreHeldUpdates()
    {
        _host.LastScanAt = _now;
        Update("linux-image", security: true);
        await _db.SaveChangesAsync();
        Assert.False(await PatchPlans.NothingToDoAsync(_db, _host, PatchScope.Security, false, _now, default));
        Hold("linux-image*");
        await _db.SaveChangesAsync();
        Assert.True(await PatchPlans.NothingToDoAsync(_db, _host, PatchScope.Security, false, _now, default));
        Update("curl");
        await _db.SaveChangesAsync();
        Assert.True(await PatchPlans.NothingToDoAsync(_db, _host, PatchScope.Security, false, _now, default));
        Assert.False(await PatchPlans.NothingToDoAsync(_db, _host, PatchScope.All, false, _now, default));
    }

    [Fact]
    public async Task Notifications_MarkHeldUpdates_AndSkipAcceptedKev()
    {
        Hold("linux-image*");
        Update("openssl", security: true, cves: "CVE-2026-1000");
        Kev("CVE-2026-1000");
        var ack = new VulnerabilityAck { CveId = "CVE-2026-1000", CreatedBy = "test", CreatedAt = _now };
        _db.VulnerabilityAcks.Add(ack);
        await _db.SaveChangesAsync();

        var notifier = new Notifier();
        await AgentEndpoints.NotifyNewSecurityAsync(_db, notifier, _host, ["linux-image-amd64", "curl"], _now, default);
        Assert.True(notifier.Reader.TryRead(out var message));
        Assert.Equal("linux-image-amd64 (held), curl", message.Message);

        await CveService.ApplyScoresAsync(_db, notifier, default);
        Assert.False(notifier.Reader.TryRead(out _)); // akzeptiert
        _db.VulnerabilityAcks.Remove(ack);
        await _db.SaveChangesAsync();
        await CveService.ApplyScoresAsync(_db, notifier, default);
        Assert.True(notifier.Reader.TryRead(out message));
        Assert.Equal(NotificationEvents.KevDetected, message.Event);
    }

    // --- Hilfen --------------------------------------------------------------------------------------

    /// <summary>Stand der Agent-Version wie im Betrieb, ohne Agent-Dateien auf dem Server.</summary>
    internal static AgentUpdateStates AgentStates(AIOPatcherOptions? options = null) =>
        new(new AgentDownloads(options ?? new AIOPatcherOptions()), new FeatureFlags(options ?? new AIOPatcherOptions()), new ScanSchedule());

    private async Task<List<HostEndpoints.HostSummaryDto>> Summaries(AgentUpdateStates? agents = null) => await HostEndpoints.EnrichAsync(_db,
        await HostEndpoints.ProjectSummaries(_db.Hosts, _now.AddHours(-1)).ToListAsync(), new ServerClock(new AIOPatcherOptions()), agents ?? AgentStates(), default);

    private Task<HostEndpoints.OverviewDto> Overview() =>
        HostEndpoints.OverviewAsync(null, _db, new AIOPatcherOptions(), new ServerClock(new AIOPatcherOptions()), AgentStates(), default);

    private Task<ReportEndpoints.PatchReport> Report() => ReportEndpoints.BuildAsync(_db, new AIOPatcherOptions(), null, 30, 14, default);

    private ManagedHost Host(string name)
    {
        var host = new ManagedHost
        {
            Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = _now, LastScanAt = _now, OsFamily = OsFamily.Linux,
            ReportedModules = JsonSerializer.Serialize(new List<ModuleInfo> { new(AgentModules.Docker, true, false, [ModuleActions.Inventory, ModuleActions.AppUpdate]) },
                ModuleJsonContext.Default.ListModuleInfo),
        };
        _db.Hosts.Add(host);
        return host;
    }

    private void Update(string name, bool security = false, string? cves = null, int days = 1) =>
        _db.PendingUpdates.Add(new PendingUpdate { Host = _host, Name = name, IsSecurity = security, Cves = cves, IsKev = cves is not null, FirstSeenAt = _now.AddDays(-days) });

    private void Hold(string pattern) => _db.PackageHolds.Add(new PackageHold { Pattern = pattern, CreatedBy = "test" });

    private void Program(string id, string? available) =>
        _db.InstalledApps.Add(new InstalledApp { Host = _host, Name = id, Version = "1.0", Source = "winget", PackageId = id, AvailableVersion = available });

    private void Kev(params string[] cves) => _db.CveInfos.AddRange(cves.Select(c => new CveInfo { Id = c, IsKev = true, KevName = "Example" }));

    private void Container(string name, string state, string cve, bool newImage = false)
    {
        _db.Containers.Add(new ContainerInfo
        {
            Host = _host, Name = name, Image = $"{name}:1", State = state, Reference = $"docker.io/library/{name}:1", ImageId = $"sha256:{name}", LocalDigest = "sha256:old",
            Recreate = RecreateState.Ok,
        });
        _db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = $"sha256:{name}", CveId = cve, Package = "libfoo", InstalledVersion = "1", FoundAt = _now });
        if (newImage)
        {
            _db.ImageChecks.Add(new ImageCheck { Reference = $"docker.io/library/{name}:1", RemoteDigest = "sha256:new", CheckedAt = _now });
        }
    }
}
