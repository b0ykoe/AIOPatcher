using System.Security.Claims;
using System.Text.Json;
using AIOPatcher.Agent.Platforms.Docker;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>Schutz vor dem Löschen: Server, Stack oder Container. Überall dieselbe Antwort, und gelöscht wird nichts davon.</summary>
public sealed class ContainerProtectionTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly ManagedHost _host;
    private readonly FeatureFlags _features = new(new AIOPatcherOptions());
    private readonly DateTime _now = DateTime.UtcNow;

    public ContainerProtectionTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _host = new ManagedHost
        {
            Site = new Site { Name = "Home" }, Name = "docker", Hostname = "docker", CertificateThumbprint = "docker", LastSeenAt = _now, OsFamily = OsFamily.Linux,
            ReportedModules = JsonSerializer.Serialize([new(AgentModules.Docker, true, false, [ModuleActions.Inventory, ModuleActions.AppUpdate, ModuleActions.Manage])],
                ModuleJsonContext.Default.ListModuleInfo),
        };
        _db.Hosts.Add(_host);
        _features.SetAsync(_db, Feature.ContainerManagement, true, "test", default).GetAwaiter().GetResult();

        // Läuft nur, wenn jemand eine Rechnung schreibt; die Compose-Datei kennt den Dienst nicht mehr
        Container("invoice-app", "invoice", "exited", "noService");
        Container("invoice-db", "invoice", "exited", "noService");
        Container("old-app", "old", "exited", "noFile");
        Container("web", "shop", "running", null);
        Container("tool", null, "exited", null);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task ProtectedStack_IsNoCleanupCase_InAnyView()
    {
        Assert.Equal(["invoice-app", "invoice-db", "old-app"], await CleanupEverywhere());

        await Protect(new(true, Stacks: ["invoice"]));
        Assert.Equal(["old-app"], await CleanupEverywhere());
        var tab = await HostEndpoints.ContainersAsync(_db, _host.Id, default);
        Assert.Equal(["invoice-app", "invoice-db"], tab.Where(c => c.Protected == "stack").Select(c => c.Name));

        // Neu angelegt oder vom Agent frisch gemeldet: Der Schutz hängt am Namen, nicht an der Zeile
        await _db.Containers.Where(c => c.ComposeProject == "invoice").ExecuteDeleteAsync();
        Container("invoice-app", "invoice", "exited", "noService");
        await _db.SaveChangesAsync();
        Assert.Equal(["old-app"], await CleanupEverywhere());

        await Protect(new(false, Stacks: ["invoice"]));
        Assert.Equal(["invoice-app", "old-app"], await CleanupEverywhere());
        Assert.Equal(["container.protect", "container.unprotect"], await _db.AuditEntries.Where(a => a.Action.StartsWith("container.")).OrderBy(a => a.Id).Select(a => a.Action).ToListAsync());
    }

    [Fact]
    public async Task ProtectedThings_CannotBeDeleted_ButStillRunAndStop()
    {
        await Protect(new(true, Stacks: ["invoice"], Containers: ["tool"]));

        Assert.Contains("Protected from deletion: invoice-db", await Refused(new(ContainerOps.Remove, ["old-app", "invoice-db"])));
        Assert.Contains("tool", await Refused(new(ContainerOps.Remove, ["tool"])));
        Assert.Contains("invoice", await Refused(new(ContainerOps.Down, Project: "invoice")));
        Assert.Contains("invoice_data", await Refused(new(ContainerOps.Clean, VolumeNames: ["old_data", "invoice_data"])));
        Assert.Contains("invoice", await Refused(new(ContainerOps.Prune, Volumes: true)));
        Assert.Empty(_db.Jobs);

        await Accepted(new(ContainerOps.Start, ["invoice-app", "invoice-db"]));
        await Accepted(new(ContainerOps.Stop, ["tool"]));
        await Accepted(new(ContainerOps.Prune));
        await Accepted(new(ContainerOps.Down, Project: "shop", Volumes: true));
        await Accepted(new(ContainerOps.Remove, ["old-app"]));

        // Volumes ohne das Präfix erkennt nur der Agent, er bekommt dafür die geschützten Stacks mit
        var clean = await Accepted(new(ContainerOps.Clean, VolumeNames: ["ledger"], KeepProjects: ["made-up"]));
        Assert.Equal(["invoice"], JsonSerializer.Deserialize(clean.Payload!, PullJsonContext.Default.ContainerManageRequest)!.KeepProjects!);
    }

    [Fact]
    public async Task ProtectedContainer_AlsoStopsComposeDown_OfItsStack()
    {
        await Protect(new(true, Containers: ["web"]));
        Assert.Contains("web", await Refused(new(ContainerOps.Down, Project: "shop")));
    }

    [Fact]
    public async Task ProtectedServer_KeepsEverything_ExceptImagesAndCache()
    {
        await Protect(new(true, Host: true));
        Assert.Empty(await CleanupEverywhere());
        Assert.All(await HostEndpoints.ContainersAsync(_db, _host.Id, default), c => Assert.Equal("host", c.Protected));
        Assert.NotNull(await Refused(new(ContainerOps.Remove, ["old-app"])));
        Assert.NotNull(await Refused(new(ContainerOps.Down, Project: "shop")));
        Assert.NotNull(await Refused(new(ContainerOps.Clean, VolumeNames: ["ledger"])));
        Assert.NotNull(await Refused(new(ContainerOps.Prune, Volumes: true)));
        await Accepted(new(ContainerOps.Clean, Images: ["sha256:" + new string('a', 64)], BuildCache: true));

        var protection = ContainerManagementEndpoints.Management(_host, await ContainerProtections.LoadAsync(_db, [_host.Id], default)).Protection!;
        Assert.True(protection.Host);
        Assert.Empty(protection.Stacks);
    }

    /// <summary>Der Löschauftrag wartet schon, wenn jemand den Schutz setzt: Er darf nicht mehr zum Agent.</summary>
    [Fact]
    public async Task WaitingDelete_IsRejected_WhenTheProtectionComesLater()
    {
        var job = await Accepted(new(ContainerOps.Remove, ["old-app"]));
        await Protect(new(true, Stacks: ["old"]));

        Assert.Null(await AgentEndpoints.DispatchJobAsync(_db, _host, null, DateTime.UtcNow, default, _features));
        await _db.SaveChangesAsync(); // macht sonst der Check-in
        Assert.Equal(JobStatus.Rejected, job.Status);
        Assert.Contains("Protected from deletion: old-app", job.Summary);
    }

    [Fact]
    public async Task Protect_ChecksNames_AndUnprotectWorksWithoutContainers()
    {
        Assert.Equal(StatusCodes.Status404NotFound, Status(await Send(new(true, Stacks: ["nope"]))));
        Assert.Equal(StatusCodes.Status404NotFound, Status(await Send(new(true, Containers: ["nope"]))));
        Assert.Equal(StatusCodes.Status400BadRequest, Status(await Send(new(true))));

        await Protect(new(true, Stacks: ["invoice"]));
        await Protect(new(true, Stacks: ["invoice"])); // doppelt: kein Fehler, kein zweiter Eintrag
        Assert.Single(_db.ContainerProtections);
        await _db.Containers.Where(c => c.ComposeProject == "invoice").ExecuteDeleteAsync(); // "compose down" auf dem Host
        await Protect(new(false, Stacks: ["invoice"]));
        Assert.Empty(_db.ContainerProtections);
    }

    [Fact]
    public void Agent_KeepsVolumesOfProtectedStacks()
    {
        var scan = new PruneScan([], [new UnusedVolume("ledger", 1, "invoice", "local"), new UnusedVolume("old_data", 1, "old", "local"), new UnusedVolume("loose", 1, null, "local")], 0, 0);
        var (_, _, volumes, skipped) = DockerManager.PlanClean(scan, new(ContainerOps.Clean, VolumeNames: ["ledger", "old_data", "loose"], KeepProjects: ["invoice"]));
        Assert.Equal(["old_data", "loose"], volumes);
        Assert.Equal(["ledger"], skipped);
    }

    /// <summary>"Update fehlgeschlagen" verschwindet, sobald der Stack auf dem Stand der Registry ist, nicht schon ohne Antwort der Registry.</summary>
    [Fact]
    public async Task FailedUpdate_IsSettled_OnceTheStackIsUpToDate()
    {
        var job = new PatchJob { HostId = _host.Id, Type = JobType.ContainerUpdate, RequestedBy = "admin:test", Packages = "web,tool", Status = JobStatus.Failed, FinishedAt = _now };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();
        Assert.Equal(["tool", "web"], await Failed());

        _db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/library/tool:1", RemoteDigest = "sha256:old", CheckedAt = _now });
        _db.ImageChecks.Add(new ImageCheck { Reference = "docker.io/library/web:1", RemoteDigest = "sha256:new", CheckedAt = _now });
        await _db.SaveChangesAsync();
        Assert.Equal(["web"], await Failed());

        async Task<List<string>> Failed() => (await HostEndpoints.ContainersAsync(_db, _host.Id, default)).Where(c => c.FailedUpdateJob == job.Id).Select(c => c.Name).ToList();
    }

    [Fact]
    public async Task UpdateSelection_TakesOnlyTheChosenOnes()
    {
        _db.ImageChecks.AddRange(new[] { "tool", "web" }.Select(n => new ImageCheck { Reference = $"docker.io/library/{n}:1", RemoteDigest = "sha256:new", CheckedAt = _now }));
        await _db.SaveChangesAsync();
        var tab = await HostEndpoints.ContainersAsync(_db, _host.Id, default);
        Assert.Equal(["tool", "web"], HostEndpoints.UpdateAllSelection(tab, null).Update);
        Assert.Equal(["web"], HostEndpoints.UpdateAllSelection(tab, null, ["web", "old-app"]).Update);
    }

    // --- Hilfen --------------------------------------------------------------------------------------

    /// <summary>Was zum Aufräumen ist, laut Containers-Reiter; CVE-Suche und Sicherheitsseite müssen dasselbe sagen.</summary>
    private async Task<List<string>> CleanupEverywhere()
    {
        _db.ChangeTracker.Clear();
        var tab = (await HostEndpoints.ContainersAsync(_db, _host.Id, default)).Where(c => c.Cleanup is not null).Select(c => c.Name).ToList();
        var lookup = await CveLookupService.AffectedContainersAsync("CVE-2026-4242", _db, default);
        var page = Assert.Single(await VulnerabilityEndpoints.ListAsync(null, _db, null, default)).Containers;
        Assert.Equal(tab, lookup.Where(c => c.Cleanup is not null).Select(c => c.Name).Order());
        Assert.Equal(tab, page.Where(c => c.Cleanup is not null).Select(c => c.Name).Order());
        return tab;
    }

    private void Container(string name, string? project, string state, string? blocker)
    {
        _db.Containers.Add(new ContainerInfo
        {
            HostId = _host.Id, Name = name, Image = $"{name}:1", State = state, Reference = $"docker.io/library/{name}:1", ImageId = $"sha256:{name}", LocalDigest = "sha256:old",
            ComposeProject = project, ComposeService = project is null ? null : name, Recreate = project is null ? RecreateState.Ok : null,
            ComposeFiles = project is null ? null : $"/opt/stacks/{project}/compose.yaml", ComposeFilesFound = blocker != "noFile", ComposeServiceMissing = blocker == "noService",
        });
        if (!_db.ImageVulnerabilities.Local.Any(v => v.ImageId == $"sha256:{name}") && !_db.ImageVulnerabilities.Any(v => v.ImageId == $"sha256:{name}"))
        {
            _db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = $"sha256:{name}", CveId = "CVE-2026-4242", Package = "libfoo", InstalledVersion = "1", FoundAt = _now });
        }
    }

    private static ClaimsPrincipal Admin => new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice")], "test"));

    private AuditLog Audit => new(_db, new HttpContextAccessor());

    private static int? Status(IResult result) => ((IStatusCodeHttpResult)result).StatusCode;

    private Task<IResult> Send(ContainerManagementEndpoints.ProtectRequest request) => ContainerManagementEndpoints.ProtectAsync(_host.Id, request, Admin, _db, Audit, default);

    private async Task Protect(ContainerManagementEndpoints.ProtectRequest request) => Assert.Equal(StatusCodes.Status204NoContent, Status(await Send(request)));

    private Task<IResult> Manage(ContainerManageRequest request) => ContainerManagementEndpoints.ManageAsync(_host.Id, request, Admin, _db, Audit, _features, default);

    private async Task<string> Refused(ContainerManageRequest request)
    {
        var result = await Manage(request);
        Assert.Equal(StatusCodes.Status409Conflict, Status(result));
        return Assert.IsType<Microsoft.AspNetCore.Http.HttpResults.ProblemHttpResult>(result).ProblemDetails.Detail!;
    }

    private async Task<PatchJob> Accepted(ContainerManageRequest request)
    {
        var before = await _db.Jobs.Select(j => j.Id).ToListAsync();
        Assert.Equal(StatusCodes.Status200OK, Status(await Manage(request)));
        return await _db.Jobs.SingleAsync(j => !before.Contains(j.Id));
    }
}
