using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>Patch-Pläne für Docker-Container: Auswahl je Host, Ausnahmen, und dass sie den normalen Patch-Plan nicht stören.</summary>
public sealed class ContainerPlanTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };
    private readonly ManagedHost _docker, _web;
    private DateTime _now = DateTime.UtcNow;

    public ContainerPlanTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _docker = Host("docker01", ModuleActions.AppUpdate, ModuleActions.AppUpdateMany, ModuleActions.Recipe);
        _web = Host("web01");
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Run_UpdatesMatchingContainers_InOneJob()
    {
        Container(_docker, "nginx", "nginx:1.27");
        Container(_docker, "grafana", "grafana/grafana:latest");
        Container(_docker, "postgres", "postgres:16");                       // ausgenommen
        Container(_docker, "redis", "redis:7", outdated: false);             // aktuell
        Container(_docker, "handmade", "busybox:latest", compose: false);    // ohne Compose, der Agent sagt nicht, ob es geht
        Container(_docker, "uptime", "uptime:1", compose: false).Recreate = RecreateState.Ok;
        Container(_docker, "leftover", "old:1").ComposeServiceMissing = true; // Überbleibsel
        Container(_docker, "mailcow", "mailcow/nginx:1").UpdateRecipe = "mailcow";
        var plan = Plan(w => w.ContainerExclude = "postgres*");

        var run = await RunbookEngine.StartRunAsync(_db, plan.Id, "admin:test", _now, null, default);
        await _db.SaveChangesAsync();
        Assert.Equal(PlanTarget.Containers, run.Target);
        Assert.Equal("docker01", Assert.Single(run.Items).HostName); // web01 hat keine Container
        await Tick();

        var job = await _db.Jobs.SingleAsync();
        Assert.Equal(JobType.ContainerUpdate, job.Type);
        Assert.Equal("grafana,nginx,uptime", job.Packages);
        Assert.Equal("Update 3 containers", job.Summary);

        (job.Status, job.StartedAt, job.FinishedAt) = (JobStatus.Succeeded, _now, _now);
        await Tick(minutes: 1);
        Assert.Equal(RunStatus.Succeeded, run.Status);
        Assert.Equal("Containers updated, host is online.", run.Items[0].Message);
    }

    [Fact]
    public async Task Run_SaysWhyThereIsNothingToDo()
    {
        Container(_docker, "handmade", "busybox:latest", compose: false);
        Container(_docker, "vpn", "vpn:1", compose: false).Recreate = RecreateState.Dependents;
        Container(_docker, "leftover", "old:1").ComposeServiceMissing = true; // zum Aufräumen, kein verpasstes Update
        var run = await RunbookEngine.StartRunAsync(_db, Plan().Id, "admin:test", _now, null, default);
        await _db.SaveChangesAsync();
        await Tick();
        Assert.Empty(_db.Jobs);
        Assert.Equal(RunItemStatus.Skipped, run.Items[0].Status);
        Assert.Contains("handmade (agent too old), vpn (other containers depend on it)", run.Items[0].Message);
        Assert.DoesNotContain("leftover", run.Items[0].Message);
        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task AgentTooOld_FailsWithAReason()
    {
        var old = Host("old", ModuleActions.AppUpdate);
        Container(old, "a", "a:1");
        Container(old, "b", "b:1");
        var run = await RunbookEngine.StartRunAsync(_db, Plan().Id, "admin:test", _now, null, default);
        await _db.SaveChangesAsync();
        await Tick();
        Assert.Equal(RunItemStatus.Failed, run.Items.Single().Status);
        Assert.Contains("too old", run.Items.Single().Message);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("postgres", null, true)]               // Image ohne Registry und Tag
    [InlineData("ghcr.io/org/*", null, true)]
    [InlineData("*:16", null, true)]
    [InlineData("shop", null, true)]                   // Compose-Projekt
    [InlineData("shop/db", null, true)]                // Projekt/Dienst
    [InlineData("SHOP-DB-1", null, true)]
    [InlineData("nginx,redis", null, false)]
    [InlineData("shop", "postgres", false)]            // Ausnahme gewinnt
    [InlineData(null, "*db*", false)]
    public void Patterns_MatchNameImageAndStack(string? include, string? exclude, bool expected) =>
        Assert.Equal(expected, ContainerPlans.Matches(include, exclude, new ContainerInfo
        {
            Name = "shop-db-1", Image = "ghcr.io/org/postgres:16", ComposeProject = "shop", ComposeService = "db",
        }));

    [Fact]
    public async Task ContainerPlan_StandsBesideTheNormalPlan()
    {
        Container(_docker, "nginx", "nginx:1.27");
        var patchday = new Runbook { Name = "Patchday", Waves = [new RunbookWave { Order = 1, Name = "All", IncludeOthers = true, Hosts = [new RunbookWaveHost { Host = _docker }] }] };
        _db.Runbooks.Add(patchday);
        await _db.SaveChangesAsync();

        RunbookEndpoints.RunbookRequest Request(string name, List<Guid> hosts, bool others) => new(name, null, RunbookFailurePolicy.ContinueAndReport, true, 127, "03:00", 120,
            [new("Docker", PatchScope.Security, true, false, hosts, IncludeOthers: others, RemoveOldKernels: true, ContainerExclude: " postgres*, ,postgres* ")], Target: PlanTarget.Containers);
        var clock = new ServerClock(new AIOPatcherOptions());
        var audit = new AuditLog(_db, new HttpContextAccessor());
        var created = Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await RunbookEndpoints.CreateRunbook(Request("Containers", [_docker.Id], true), _db, clock, audit, default)).Value!;

        var group = Assert.Single(created.Waves);
        Assert.Equal((PatchScope.All, false, false, "postgres*"), (group.Scope, group.AllowReboot, group.RemoveOldKernels, group.ContainerExclude));
        Assert.Equal("docker01", Assert.Single(group.Members!).Name); // "alle übrigen" nur Hosts mit Containern

        _db.ChangeTracker.Clear();
        var normal = await PatchPlans.ResolveAsync(_db, default);
        Assert.Equal((patchday.Id, PlanVia.Host), (normal[_docker.Id].PlanId, normal[_docker.Id].Via));

        // Innerhalb der Container-Pläne gilt weiter: ausgewählt nur in einem, "alle übrigen" nur einmal
        Assert.IsType<ProblemHttpResult>(await RunbookEndpoints.CreateRunbook(Request("Second", [], true), _db, clock, audit, default));
        _db.ChangeTracker.Clear();
        Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await RunbookEndpoints.CreateRunbook(Request("Second", [_docker.Id], false), _db, clock, audit, default));
        Assert.Equal(["Patchday", "Second"], await _db.RunbookWaveHosts.Where(m => m.HostId == _docker.Id).Select(m => m.Wave!.Runbook!.Name).OrderBy(n => n).ToListAsync());
    }

    [Fact]
    public async Task DisabledAppUpdates_KeepTheEventOpen()
    {
        var plan = Plan(_ => { }, new PlanTrigger(PlanTriggerKind.NewImage));
        var features = new FeatureFlags(new AIOPatcherOptions());
        Assert.False(features.IsOn(Feature.AppUpdates)); // Grundeinstellung: aus
        Container(_docker, "nginx", "nginx:1.27");
        await _db.SaveChangesAsync();
        await Tick(features: features);
        await Tick(minutes: 10, features: features);
        Assert.Empty(_db.RunbookRuns);
        Assert.Equal(FeatureFlags.DisabledMessage(Feature.AppUpdates), plan.LastWindowNote);

        await features.SetAsync(_db, Feature.AppUpdates, true, "admin", default);
        await Tick(minutes: 1, features: features);
        Assert.Single(_db.RunbookRuns);
    }

    // --- Apps mit eigenem Update-Skript ----------------------------------------------------------------

    [Fact]
    public async Task AppWithNewVersion_RunsItsScript_InOneJobWithTheOtherContainers()
    {
        Container(_docker, "nginx", "nginx:1.27");
        Mailcow(available: "2026-11b");
        // Die Ausnahme für Datenbanken meint einzelne Container: mailcow bringt seine mit und kümmert sich selbst darum
        Plan(w => (w.RunAppScripts, w.ContainerExclude) = (true, "*postgres*,*mariadb*,*mysql*"));
        var run = await StartAndTick();

        var job = await _db.Jobs.SingleAsync();
        Assert.Equal("Update mailcow: dockerized to 2026-11b and 1 container", job.Summary);
        Assert.Equal("nginx,mailcow-mysql-1", job.Packages);
        var request = HostEndpoints.RecipeOf(job)!;
        Assert.Equal(("mailcow", "mailcow-mysql-1", true), (request.Recipe, request.Container, request.OnlyIfNewer));
        Assert.Equal(["nginx"], request.Containers!);

        await Finish(JobStatus.Succeeded);
        await Tick(minutes: 1);
        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task AppAlone_NeedsNoOtherContainers()
    {
        Mailcow(available: "2026-11b");
        Plan(w => w.RunAppScripts = true);
        await StartAndTick();
        var job = await _db.Jobs.SingleAsync();
        Assert.Equal("Update mailcow: dockerized to 2026-11b", job.Summary);
        Assert.Null(HostEndpoints.RecipeOf(job)!.Containers);
    }

    [Theory]
    [InlineData("2026-11b", true, null, false, "", "mailcow-mysql-1 (own update script)")]        // Schalter aus
    [InlineData(null, true, null, true, "", "mailcow: dockerized: up to date (2026-09)")]
    [InlineData("2026-11b", false, null, true, "", "not allowed on the host (allowUpdateRecipes)")]
    [InlineData("2026-11b", true, "timeout", true, "", "check for a new version failed (timeout)")]
    [InlineData("2026-11b", true, null, true, "mailcow", "mailcow-mysql-1 (own update script)")]  // ausgenommen
    public async Task App_IsLeftAlone_WithAReason(string? available, bool allowed, string? error, bool scripts, string exclude, string expected)
    {
        Mailcow(available, allowed, error);
        Plan(w => (w.RunAppScripts, w.ContainerExclude) = (scripts, exclude));
        var run = await StartAndTick();
        Assert.Empty(_db.Jobs);
        Assert.Equal(RunItemStatus.Skipped, run.Items[0].Status);
        Assert.Contains(expected, run.Items[0].Message);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("mailcow", null, true)]
    [InlineData("mailcowdocker*", null, true)]
    [InlineData("nginx", null, false)]                 // meint einen einzelnen Container, nicht die ganze App
    [InlineData(null, "*mysql*", true)]
    [InlineData(null, "mailcow*", false)]
    public void Patterns_ApplyToTheAppAsAWhole(string? include, string? exclude, bool expected) =>
        Assert.Equal(expected, ContainerPlans.Matches(include, exclude, new ContainerPlans.App("mailcow", "mailcowdockerized", [])));

    [Fact]
    public async Task NewAppVersion_Triggers_OncePerVersion_AndOnlyForTheApp()
    {
        var nginx = Container(_docker, "nginx", "nginx:1.27", outdated: false);
        Mailcow(available: null);
        Plan(w => w.RunAppScripts = true, new PlanTrigger(PlanTriggerKind.AppVersion));
        await Tick();
        Assert.Empty(_db.RunbookTriggerHits);

        Outdate(nginx, "sha256:v2"); // nicht der Auslöser, bleibt also draußen
        Release("2026-11");
        await Tick();
        await Tick(minutes: 6);
        await Tick();
        var run = await _db.RunbookRuns.SingleAsync();
        Assert.Equal("mailcow: dockerized 2026-11 (installed: 2026-09): docker01", run.TriggerReason);
        Assert.Equal("mailcow-mysql-1", (await _db.Jobs.SingleAsync()).Packages);

        // Skript gescheitert: dieselbe Version nicht in Dauerschleife, erst die nächste
        await Finish(JobStatus.Failed);
        await Tick(minutes: 1);
        await Tick(minutes: 24 * 60);
        Assert.Single(_db.RunbookRuns);
        Release("2026-11b");
        await Tick();
        await Tick(minutes: 6);
        Assert.Equal(2, await _db.RunbookRuns.CountAsync());
    }

    [Fact]
    public async Task ExploitedHoleInAnAppContainer_Triggers_OnlyWithScriptsAndANewVersion()
    {
        Mailcow(available: "2026-11");
        _db.CveInfos.Add(new CveInfo { Id = "CVE-2026-1000", IsKev = true, Cvss = 9.8 });
        _db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = "sha256:id-mailcow-nginx-1", CveId = "CVE-2026-1000", Package = "openssl", FoundAt = _now });
        var plan = Plan(w => w.RunAppScripts = true, new PlanTrigger(PlanTriggerKind.Kev), new PlanTrigger(PlanTriggerKind.NewImage));
        Assert.Equal("mailcow-nginx-1", Assert.Single(await ReactivePlans.MatchAsync(_db, plan, _now, default)).Container);

        plan.Waves[0].RunAppScripts = false;
        Assert.Empty(await ReactivePlans.MatchAsync(_db, plan, _now, default));
        plan.Waves[0].RunAppScripts = true;
        Release(null);
        Assert.Empty(await ReactivePlans.MatchAsync(_db, plan, _now, default));
    }

    [Fact]
    public void AppVersionTrigger_NeedsAGroupThatRunsScripts()
    {
        List<PlanTrigger> triggers = [new(PlanTriggerKind.AppVersion)];
        Assert.Null(ReactivePlans.Invalid(PlanTarget.Containers, triggers, anyReboot: false, anyAppScripts: true));
        Assert.Contains("update script", ReactivePlans.Invalid(PlanTarget.Containers, triggers, anyReboot: false, anyAppScripts: false));
        Assert.NotNull(ReactivePlans.Invalid(PlanTarget.System, triggers, anyReboot: true, anyAppScripts: true));
    }

    // --- Reaktiv -------------------------------------------------------------------------------------

    [Fact]
    public async Task NewImage_UpdatesOnlyTheAffectedContainers_AndEachImageOnce()
    {
        var nginx = Container(_docker, "nginx", "nginx:1.27", outdated: false);
        var redis = Container(_docker, "redis", "redis:7", outdated: false);
        var plan = Plan(w => w.ContainerExclude = "postgres", new PlanTrigger(PlanTriggerKind.NewImage));
        await Tick();
        Assert.Empty(_db.RunbookTriggerHits);

        Outdate(nginx, "sha256:v2");
        Container(_docker, "postgres", "postgres:16");
        await Tick();
        await Tick(minutes: 6);
        await Tick();
        var run = await _db.RunbookRuns.Include(r => r.Items).SingleAsync();
        Assert.Equal("new image nginx:1.27: docker01/nginx", run.TriggerReason);
        Assert.Equal("nginx", Assert.Single(run.Items).Containers);
        Assert.Equal("nginx", (await _db.Jobs.SingleAsync()).Packages);

        // Update gescheitert: dasselbe Image löst nicht noch einmal aus, erst das nächste
        await Finish(JobStatus.Failed);
        await Tick(minutes: 1);
        await Tick(minutes: 24 * 60);
        Assert.Single(_db.RunbookRuns);
        Outdate(nginx, "sha256:v3");
        Outdate(redis, "sha256:r2");
        await Tick();
        await Tick(minutes: 6);
        await Tick();
        Assert.Equal(2, await _db.RunbookRuns.CountAsync());
        Assert.Equal("nginx,redis", (await _db.Jobs.OrderByDescending(j => j.CreatedAt).FirstAsync()).Packages);
        Assert.Null((await _db.Runbooks.AsNoTracking().SingleAsync(r => r.Id == plan.Id)).LastWindowNote);
    }

    [Fact]
    public async Task ExploitedHoleInAnImage_Triggers_OnlyOnceANewImageIsThere()
    {
        var app = Container(_docker, "shop", "shop:1", outdated: false);
        _db.CveInfos.Add(new CveInfo { Id = "CVE-2026-1000", IsKev = true, Cvss = 9.8 });
        _db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = app.ImageId!, CveId = "CVE-2026-1000", Package = "openssl", FoundAt = _now });
        var plan = Plan(_ => { }, new PlanTrigger(PlanTriggerKind.Kev));
        Assert.Empty(await ReactivePlans.MatchAsync(_db, plan, _now, default));

        Outdate(app, "sha256:v2");
        await _db.SaveChangesAsync();
        var match = Assert.Single(await ReactivePlans.MatchAsync(_db, plan, _now, default));
        Assert.Equal("CVE-2026-1000 (actively exploited) in openssl, image shop:1", match.Detail);
        Assert.Equal("shop", match.Container);
    }

    /// <summary>Was Debian für unwichtig hält, startet keinen Plan; das gleichnamige Paket eines anderen schon. Aktiv Ausgenutztes startet immer.</summary>
    [Fact]
    public async Task DebianRating_StopsThePlan_OnlyForDebiansOwnPackages()
    {
        _db.CveInfos.AddRange(new CveInfo { Id = "CVE-2026-1000", Cvss = 9.8, Epss = 0.5 }, new CveInfo { Id = "CVE-2026-2000", IsKev = true, Cvss = 7 });
        _db.DebianUrgencies.AddRange(new DebianCveUrgency { Source = "openssl", CveId = "CVE-2026-1000", Urgency = "unimportant" },
            new DebianCveUrgency { Source = "openssl", CveId = "CVE-2026-2000", Urgency = "unimportant" });
        Vulnerable("debian", "CVE-2026-1000", debian: true);
        Vulnerable("alpine", "CVE-2026-1000", debian: false);
        Vulnerable("exploited", "CVE-2026-2000", debian: true);
        var plan = Plan(_ => { }, new PlanTrigger(PlanTriggerKind.Cvss, 9), new PlanTrigger(PlanTriggerKind.Epss, 10), new PlanTrigger(PlanTriggerKind.Kev));
        await _db.SaveChangesAsync();

        var matches = await ReactivePlans.MatchAsync(_db, plan, _now, default);
        Assert.Equal([("alpine", PlanTriggerKind.Cvss), ("alpine", PlanTriggerKind.Epss), ("exploited", PlanTriggerKind.Kev)],
            matches.Select(m => (m.Container!, m.Kind)).OrderBy(m => m.Item1).ThenBy(m => m.Kind == PlanTriggerKind.Epss));

        void Vulnerable(string name, string cve, bool debian) => _db.ImageVulnerabilities.Add(new ImageVulnerability
        {
            ImageId = Container(_docker, name, $"{name}:1").ImageId!, CveId = cve, Package = "openssl", InstalledVersion = "1", FoundAt = _now, DebianBuild = debian,
        });
    }

    [Theory]
    [InlineData("running", "unhealthy", "shop is unhealthy")]
    [InlineData("restarting", null, "shop keeps restarting")]
    [InlineData("running", "healthy", null)]
    [InlineData("exited", "unhealthy", null)]
    public async Task UnhealthyContainer_Triggers_IfThereIsANewImage(string state, string? health, string? expected)
    {
        var app = Container(_docker, "shop", "shop:1");
        (app.State, app.Health) = (state, health);
        var plan = Plan(_ => { }, new PlanTrigger(PlanTriggerKind.ContainerUnhealthy));
        Assert.Equal(expected, (await ReactivePlans.MatchAsync(_db, plan, _now, default)).SingleOrDefault()?.Detail);
    }

    // --- Hilfen --------------------------------------------------------------------------------------

    private ManagedHost Host(string name, params string[] dockerActions)
    {
        var host = new ManagedHost
        {
            Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = _now, LastScanAt = _now, OsFamily = OsFamily.Linux,
            ReportedModules = System.Text.Json.JsonSerializer.Serialize(new List<ModuleInfo> { new(AgentModules.Docker, true, false, [ModuleActions.Inventory, .. dockerActions]) },
                ModuleJsonContext.Default.ListModuleInfo),
        };
        _db.Hosts.Add(host);
        return host;
    }

    private ContainerInfo Container(ManagedHost host, string name, string image, bool outdated = true, bool compose = true)
    {
        var container = new ContainerInfo
        {
            Host = host, Name = name, Image = image, Reference = "docker.io/library/" + image, ImageId = "sha256:id-" + name, LocalDigest = "sha256:v1", State = "running", SeenAt = _now,
            ComposeProject = compose ? name : null, ComposeService = compose ? name : null, ComposeFiles = compose ? $"/opt/{name}/compose.yml" : null, ComposeFilesFound = compose,
        };
        _db.Containers.Add(container);
        _db.ImageChecks.Add(new ImageCheck { Reference = container.Reference, RemoteDigest = outdated ? "sha256:v2" : "sha256:v1", CheckedAt = _now });
        return container;
    }

    /// <summary>mailcow mit zwei Containern; die mitgelieferte Datenbank hat unter ihrem Tag ein neues Image.</summary>
    private void Mailcow(string? available, bool allowed = true, string? error = null)
    {
        foreach (var container in new[] { Container(_docker, "mailcow-nginx-1", "ghcr.io/mailcow/nginx:1", outdated: false), Container(_docker, "mailcow-mysql-1", "mariadb:10.11") })
        {
            (container.ComposeProject, container.UpdateRecipe, container.UpdateRecipeAllowed) = ("mailcowdockerized", "mailcow", allowed);
            (container.UpdateRecipeVersion, container.UpdateRecipeAvailable, container.UpdateRecipeError, container.UpdateRecipeCheckedAt) = ("2026-09", available, error, _now);
        }
    }

    private void Release(string? version)
    {
        foreach (var container in _db.Containers.Local.Where(c => c.UpdateRecipe is not null))
        {
            container.UpdateRecipeAvailable = version;
        }

        _db.SaveChanges();
    }

    private async Task<RunbookRun> StartAndTick()
    {
        var run = await RunbookEngine.StartRunAsync(_db, (await _db.Runbooks.SingleAsync()).Id, "admin:test", _now, null, default);
        await _db.SaveChangesAsync();
        await Tick();
        return run;
    }

    private void Outdate(ContainerInfo container, string digest) => _db.ImageChecks.Local.Single(i => i.Reference == container.Reference).RemoteDigest = digest;

    private Runbook Plan(Action<RunbookWave>? configure = null, params PlanTrigger[] triggers)
    {
        var wave = new RunbookWave { Order = 1, Name = "Docker", Scope = PatchScope.All, IncludeOthers = true };
        configure?.Invoke(wave);
        var plan = new Runbook
        {
            Name = "Containers", Target = PlanTarget.Containers, FailurePolicy = RunbookFailurePolicy.ContinueAndReport, Waves = [wave],
            Reactive = triggers.Length > 0, TriggersEnabled = triggers.Length > 0, Triggers = ReactivePlans.Serialize(triggers),
        };
        _db.Runbooks.Add(plan);
        _db.SaveChanges();
        return plan;
    }

    private async Task Tick(int minutes = 0, FeatureFlags? features = null)
    {
        _now = _now.AddMinutes(minutes);
        foreach (var host in await _db.Hosts.ToListAsync())
        {
            host.LastSeenAt = _now.AddSeconds(1);
        }

        await _db.SaveChangesAsync();
        await RunbookEngine.TickAsync(_db, TimeZoneInfo.Utc, _now, default, triggers: new TriggerCheck(TimeSpan.FromMinutes(10), features));
    }

    private async Task Finish(JobStatus status)
    {
        var job = await _db.Jobs.SingleAsync(j => j.Status == JobStatus.Queued);
        (job.Status, job.StartedAt, job.FinishedAt) = (status, _now, _now);
        await _db.SaveChangesAsync();
    }
}
