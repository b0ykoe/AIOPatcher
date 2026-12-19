using System.Net;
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
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

/// <summary>
/// Was als Container-Update zählt, was zum Aufräumen ist und was bei den Lücken ein Befund ist: überall dieselbe Antwort
/// (Zähler, Containers-Reiter, Meldungen, CVE-Ansichten).
/// </summary>
public sealed class ContainerRulesTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };
    private readonly ManagedHost _docker;
    private readonly DateTime _now = DateTime.UtcNow;

    public ContainerRulesTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _docker = Host("docker01", ModuleActions.AppUpdate, ModuleActions.AppUpdateMany);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Count_OnlyWhatCanReallyBeUpdated_AndTheTabSaysTheSame()
    {
        // zählt: vollständige Stacks und einzelne Container, laufend oder gestoppt
        Compose("blog", "web");
        Compose("wiki", "app").State = "exited";
        Single("uptime", RecreateState.Ok);
        Single("old-tool", RecreateState.Ok).State = "exited";
        // zählt nicht: aktuell, Überbleibsel, Datei weg, Portainer, nicht sicher neu anzulegen, Agent zu alt
        Compose("shop", "web", outdated: false);
        Compose("shop", "old").ComposeServiceMissing = true;
        Compose("test", "api", found: false);
        Compose("media", "player", found: false, files: "/data/compose/3/docker-compose.yml");
        Single("vpn", RecreateState.Dependents);
        Single("uptime-old", RecreateState.Backup);
        Single("unknown", null);
        await _db.SaveChangesAsync();

        Assert.Equal(4, (await ContainerRules.CountUpdatesAsync(_db, [_docker.Id], default))[_docker.Id]);

        var tab = await HostEndpoints.ContainersAsync(_db, _docker.Id, default, await Features());
        Assert.Equal(["blog-web", "old-tool", "uptime", "wiki-app"], tab.Where(c => c.UpdateAvailable).Select(c => c.Name));
        Assert.Equal([("shop-old", "noService"), ("test-api", "noFile"), ("uptime-old", RecreateState.Backup)], tab.Where(c => c.Cleanup is not null).Select(c => (c.Name, c.Cleanup!)));
        Assert.All(tab.Where(c => c.Cleanup is not null), c => Assert.True(c.NewImage)); // das Image ist neu, ein Update ist es trotzdem nicht

        var (names, skipped) = HostEndpoints.UpdateAllSelection(tab, null);
        Assert.Equal(["blog-web", "old-tool", "uptime", "wiki-app"], names);
        Assert.Equal([("media-player", "portainer"), ("unknown", "agent"), ("vpn", RecreateState.Dependents)], skipped.Select(s => (s.Name, s.Reason)));
    }

    [Fact]
    public async Task Count_AppWithUpdateScript_Once_AndOnlyForANewVersion()
    {
        var parts = new[] { "nginx", "postfix", "mysql" }.Select(s => Compose("mailcowdockerized", s)).ToList();
        foreach (var part in parts)
        {
            (part.UpdateRecipe, part.UpdateRecipeAllowed, part.UpdateRecipeVersion) = ("mailcow", true, "2026-09");
        }

        await _db.SaveChangesAsync();
        Assert.Empty(await ContainerRules.CountUpdatesAsync(_db, [_docker.Id], default)); // neue Images allein sind hier keine Updates

        parts.ForEach(p => p.UpdateRecipeAvailable = "2026-11");
        await _db.SaveChangesAsync();
        Assert.Equal(1, (await ContainerRules.CountUpdatesAsync(_db, [_docker.Id], default))[_docker.Id]);
    }

    [Fact]
    public async Task Count_NothingOnHostsWhoseAgentCannotUpdate()
    {
        var old = Host("old");
        Compose("blog", "web", host: old);
        await _db.SaveChangesAsync();
        Assert.Empty(await ContainerRules.CountUpdatesAsync(_db, [_docker.Id, old.Id], default));
    }

    [Theory]
    [InlineData("running", true)]
    [InlineData("restarting", true)]
    [InlineData("paused", true)]
    [InlineData(null, true)]
    [InlineData("exited", false)]
    [InlineData("created", false)]
    [InlineData("dead", false)]
    public void IsRunning_UnknownCountsAsRunning(string? state, bool expected) =>
        Assert.Equal(expected, ContainerRules.IsRunning(new ContainerInfo { Name = "x", Image = "x", State = state }));

    [Fact]
    public async Task NewImage_IsNotReportedForLeftovers()
    {
        var leftover = Compose("shop", "old");
        leftover.ComposeServiceMissing = true;
        var web = Compose("blog", "web");
        _db.ImageChecks.Local.ToList().ForEach(i => i.CheckedAt = _now.AddDays(-2));
        await _db.SaveChangesAsync();

        var notifier = new Notifier();
        var service = new ContainerUpdateService(null!, new StubFactory(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Add("Docker-Content-Digest", "sha256:v2");
            return response;
        }), new AIOPatcherOptions(), notifier, NullLogger<ContainerUpdateService>.Instance, await Features(), new ScanSchedule());
        await service.RunOnceAsync(_db, _now, default);

        Assert.True(notifier.Reader.TryRead(out var message));
        Assert.Equal($"New image: {web.Reference}", message.Title);
        Assert.False(notifier.Reader.TryRead(out _));
        // Kommt der Dienst zurück in die Compose-Datei, wird das Image noch gemeldet
        Assert.Null((await _db.ImageChecks.SingleAsync(i => i.Reference == leftover.Reference)).NotifiedDigest);
    }

    /// <summary>Prüfung aus: Ein altes Ergebnis zählt nirgends weiter, und "Neu prüfen" legt keins an.</summary>
    [Fact]
    public async Task ChecksTurnedOff_ForgetOldResults()
    {
        var web = Compose("blog", "web");
        await _db.SaveChangesAsync();
        Assert.True((await ContainerUpdateState.LoadAsync(_db, [web], default)).HasNewImage(web));

        var features = await Features();
        await features.SetAsync(_db, Feature.ContainerChecks, false, "admin:test", default);
        var service = new ContainerUpdateService(null!, new StubFactory(_ => throw new InvalidOperationException("registry asked")), new AIOPatcherOptions(), new Notifier(),
            NullLogger<ContainerUpdateService>.Instance, features, new ScanSchedule());
        await service.RunOnceAsync(_db, _now, default);
        await service.RecheckHostAsync(_db, web.HostId, _now, default);

        Assert.Equal(0, await _db.ImageChecks.CountAsync());
        var state = await ContainerUpdateState.LoadAsync(_db, [web], default);
        Assert.Equal((false, (ImageCheck?)null), (state.HasNewImage(web), state.Check(web)));
    }

    // --- Lücken in Images --------------------------------------------------------------------------------

    private const string Cve = "CVE-2026-4242";

    [Fact]
    public async Task Vulnerability_OnlyInStoppedContainers_IsNotAFinding()
    {
        var tool = Single("old-tool", RecreateState.Ok);
        (tool.State, tool.FinishedAt) = ("exited", _now.AddDays(-90));
        var leftover = Compose("shop", "old");
        (leftover.State, leftover.ComposeServiceMissing) = ("exited", true);
        Vulnerable(tool, leftover);
        await _db.SaveChangesAsync();

        var row = Assert.Single(await Vulnerabilities());
        Assert.True(row.Inactive);
        Assert.All(row.Containers, c => Assert.False(c.Running));
        Assert.Equal(("noService", false), (row.Containers.Single(c => c.Name == "shop-old").Cleanup, row.Containers.Single(c => c.Name == "shop-old").Update));
        var stopped = row.Containers.Single(c => c.Name == "old-tool");
        Assert.Equal((true, tool.FinishedAt), (stopped.Update, stopped.StoppedAt));

        tool.State = "running"; // läuft wieder: sofort wieder ein Befund
        await _db.SaveChangesAsync();
        row = Assert.Single(await Vulnerabilities());
        Assert.False(row.Inactive);
        Assert.Equal("old-tool", row.Containers[0].Name); // laufende zuerst
        Assert.Null(row.Containers[0].StoppedAt);
    }

    [Fact]
    public async Task Vulnerability_RunningLeftover_StaysAFinding_MarkedForCleanup()
    {
        var leftover = Compose("test", "api", found: false);
        Vulnerable(leftover);
        await _db.SaveChangesAsync();

        var row = Assert.Single(await Vulnerabilities());
        Assert.False(row.Inactive); // läuft, also angreifbar
        Assert.Equal(("noFile", false), (row.Containers.Single().Cleanup, row.Containers.Single().Update));
    }

    [Fact]
    public async Task Vulnerability_AcceptedOnTheHostThatRunsIt_IsNotKeptOpenByAStoppedContainer()
    {
        var other = Host("docker02", ModuleActions.AppUpdate);
        var running = Compose("blog", "web");
        var stopped = Compose("shop", "web", host: other);
        stopped.State = "exited";
        Vulnerable(running, stopped);
        _db.VulnerabilityAcks.Add(new VulnerabilityAck { CveId = Cve, HostId = _docker.Id, CreatedBy = "test", CreatedAt = _now });
        await _db.SaveChangesAsync();
        Assert.True(Assert.Single(await Vulnerabilities()).Acknowledged);
    }

    [Fact]
    public async Task ExploitedVulnerability_IsReported_OnceSomethingRuns()
    {
        var tool = Single("old-tool", RecreateState.Ok);
        tool.State = "exited";
        _db.CveInfos.Add(new CveInfo { Id = Cve, IsKev = true, KevName = "Example" });
        var set = new ImagePackageSet
        {
            ImageId = tool.ImageId!, OsId = "debian", OsVersion = "12", Format = "dpkg", Ecosystem = "Debian:12", PackageCount = 1, CollectedAt = _now,
            Packages = JsonSerializer.Serialize<IReadOnlyList<ImagePackage>>([new ImagePackage("libfoo", "1.0")], PullJsonContext.Default.IReadOnlyListImagePackage),
        };
        _db.ImagePackageSets.Add(set);
        await _db.SaveChangesAsync();

        var notifier = new Notifier();
        var service = new CveService(null!, new StubFactory(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{ \"results\": [ { \"vulns\": [ { \"id\": \"DEBIAN-" + Cve + "\" } ] } ] }", System.Text.Encoding.UTF8, "application/json"),
        }), new AIOPatcherOptions(), notifier, NullLogger<CveService>.Instance);

        await Scan(hours: 0);
        Assert.Equal(Cve, (await _db.ImageVulnerabilities.SingleAsync()).CveId);
        Assert.False(notifier.Reader.TryRead(out _)); // gestoppt: kein Alarm
        Assert.Null(set.NotifiedKevCves);

        tool.State = "running";
        await _db.SaveChangesAsync();
        await Scan(hours: 12);
        Assert.True(notifier.Reader.TryRead(out var message));
        Assert.Contains("old-tool", message.Title);
        Assert.Equal((NotificationEvents.KevDetected, NotificationSeverity.Critical), (message.Event, message.Severity)); // ein neueres Image liegt bereit

        await Scan(hours: 24);
        Assert.False(notifier.Reader.TryRead(out _)); // nur einmal

        async Task Scan(int hours)
        {
            await service.ScanImagesAsync(_db, false, _now.AddHours(hours), default);
            await FixWatch.RunAsync(_db, notifier, service, _now.AddHours(hours), default);
        }
    }

    // --- Hilfen --------------------------------------------------------------------------------------

    private async Task<FeatureFlags> Features()
    {
        var features = new FeatureFlags(new AIOPatcherOptions());
        await features.SetAsync(_db, Feature.AppUpdates, true, "admin:test", default);
        return features;
    }

    private Task<List<VulnerabilityEndpoints.VulnerabilityDto>> Vulnerabilities() => VulnerabilityEndpoints.ListAsync(null, _db,
        new CveService(null!, new StubFactory(_ => new HttpResponseMessage(HttpStatusCode.Forbidden)), new AIOPatcherOptions(), new Notifier(), NullLogger<CveService>.Instance), default);

    private void Vulnerable(params ContainerInfo[] containers)
    {
        _db.CveInfos.Add(new CveInfo { Id = Cve, IsKev = true, KevName = "Example" });
        _db.ImageVulnerabilities.AddRange(containers.Select(c => new ImageVulnerability { ImageId = c.ImageId!, CveId = Cve, Package = "libfoo", InstalledVersion = "1.0", FoundAt = _now }));
    }

    private ManagedHost Host(string name, params string[] dockerActions)
    {
        var host = new ManagedHost
        {
            Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = _now, OsFamily = OsFamily.Linux,
            ReportedModules = JsonSerializer.Serialize(new List<ModuleInfo> { new(AgentModules.Docker, true, false, [ModuleActions.Inventory, .. dockerActions]) },
                ModuleJsonContext.Default.ListModuleInfo),
        };
        _db.Hosts.Add(host);
        return host;
    }

    private ContainerInfo Compose(string project, string service, bool outdated = true, bool found = true, string? files = null, ManagedHost? host = null) =>
        Add(new ContainerInfo
        {
            Name = $"{project}-{service}", Image = $"{project}-{service}:1", ComposeProject = project, ComposeService = service,
            ComposeFiles = files ?? $"/opt/stacks/{project}/compose.yaml", ComposeFilesFound = found,
        }, outdated, host);

    private ContainerInfo Single(string name, string? recreate) => Add(new ContainerInfo { Name = name, Image = name + ":1", Recreate = recreate }, true, null);

    private ContainerInfo Add(ContainerInfo container, bool outdated, ManagedHost? host)
    {
        (container.Host, container.State, container.SeenAt) = (host ?? _docker, "running", _now);
        (container.Reference, container.ImageId, container.LocalDigest) = ("docker.io/library/" + container.Image, "sha256:id-" + container.Name, "sha256:v1");
        _db.Containers.Add(container);
        if (!_db.ImageChecks.Local.Any(i => i.Reference == container.Reference))
        {
            _db.ImageChecks.Add(new ImageCheck { Reference = container.Reference, RemoteDigest = outdated ? "sha256:v2" : "sha256:v1", CheckedAt = _now });
        }

        return container;
    }

    private sealed class StubFactory(Func<string, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond));

        private sealed class Handler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request.RequestUri!.ToString()));
        }
    }
}
