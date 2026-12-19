using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Notifications;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

/// <summary>Portainer-Stacks in Patch-Plänen: Zuordnung zum Host, immer der ganze Stack, Ausnahmen, Wartezeit, Ablauf vor dem Agent.</summary>
public sealed class PortainerPlanTests : IDisposable
{
    private const string Old = "sha256:1111111111111111111111111111111111111111111111111111111111111111";
    private const string New = "sha256:2222222222222222222222222222222222222222222222222222222222222222";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly IntegrationHttp _http = new(new EphemeralDataProtectionProvider());
    private readonly FakePortainer _portainer = new();
    private readonly ManagedHost _docker;
    private readonly Integration _integration;
    private readonly List<PortainerStack> _stacks = [];
    private DateTime _now = DateTime.UtcNow;

    public PortainerPlanTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _docker = new ManagedHost
        {
            Site = new Site { Name = "Homelab" }, Name = "docker01", Hostname = "docker01", CertificateThumbprint = "docker01", LastSeenAt = _now, LastScanAt = _now, OsFamily = OsFamily.Linux,
            ReportedModules = JsonSerializer.Serialize([new(AgentModules.Docker, true, false, [ModuleActions.Inventory, ModuleActions.AppUpdate, ModuleActions.AppUpdateMany])],
                ModuleJsonContext.Default.ListModuleInfo),
        };
        _integration = new Integration
        {
            Name = "portainer01", Type = IntegrationType.Portainer, Enabled = true, BaseUrl = "https://portainer.example:9443", ProtectedSecret = _http.Protect("ptr_secret"),
        };
        _db.AddRange(_docker, _integration);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // --- Auswahl --------------------------------------------------------------------------------------

    [Fact]
    public async Task SwitchedOff_LeavesStacksAlone_AndSaysWhy()
    {
        Stack(5, "media", ("player", true));
        var run = await StartAndTick(Plan(w => w.IncludePortainerStacks = false));

        Assert.Empty(_db.StackUpdateJobs);
        Assert.Equal(RunItemStatus.Skipped, run.Items[0].Status);
        Assert.Contains("media-player-1 (Portainer stack, not switched on in this group)", run.Items[0].Message);
        Assert.Equal((RunStatus.Succeeded, "Nothing to do: 1 skipped."), (run.Status, run.Message));
    }

    [Fact]
    public async Task Stack_RunsThroughPortainer_ThenTheAgent()
    {
        Stack(5, "media", ("player", true), ("cache", false));
        AgentContainer("nginx");
        var run = await StartAndTick(Plan());

        var update = await _db.StackUpdateJobs.SingleAsync();
        Assert.Equal((5, 1, "media", "runbook:Containers", run.Items[0].Id, null), (update.StackId, update.EnvironmentId, update.StackName, update.RequestedBy, update.RunItemId!.Value, update.KeepContainers));
        Assert.Empty(_db.Jobs); // erst wenn Portainer fertig ist
        Assert.Equal("Portainer is redeploying: media", run.Items[0].Message);

        await Tick(minutes: 1);
        Assert.Empty(_db.Jobs);

        await Finish(update, JobStatus.Succeeded);
        await Tick(minutes: 1);
        var job = await _db.Jobs.SingleAsync();
        Assert.Equal("nginx", job.Packages);
        Assert.Equal(RunItemStatus.Running, run.Items[0].Status);

        (job.Status, job.StartedAt, job.FinishedAt) = (JobStatus.Succeeded, _now, _now);
        await Tick(minutes: 1);
        Assert.Single(_db.StackUpdateJobs); // der Stack nicht noch einmal
        Assert.Equal((RunItemStatus.Succeeded, "Redeployed through Portainer: media. Containers updated, host is online."), (run.Items[0].Status, run.Items[0].Message));
        Assert.Equal(RunStatus.Succeeded, run.Status);
    }

    [Fact]
    public async Task OnlyStacks_WaitsUntilTheHostReportsBack()
    {
        Stack(5, "media", ("player", true));
        var run = await StartAndTick(Plan());
        var update = await _db.StackUpdateJobs.SingleAsync();
        (update.Status, update.StartedAt, update.FinishedAt) = (JobStatus.Succeeded, _now, _now.AddMinutes(5)); // fertig, nachdem sich der Host zuletzt gemeldet hat
        await Tick(minutes: 1);
        Assert.Equal(RunItemStatus.Verifying, run.Items[0].Status);

        await Tick(minutes: 6);
        Assert.Equal((RunItemStatus.Succeeded, "Redeployed through Portainer: media. Host is online."), (run.Items[0].Status, run.Items[0].Message));
        Assert.Empty(_db.Jobs);
    }

    /// <summary>Portainer zieht immer den ganzen Stack: Hätte die ausgenommene Datenbank auch ein neues Image, bleibt er liegen.</summary>
    [Fact]
    public async Task ExcludedContainerWithNewImage_HoldsBackTheStack()
    {
        Stack(5, "cloud", ("app", true), ("mariadb", true));
        Stack(6, "wiki", ("web", true), ("mariadb11", false));
        var run = await StartAndTick(Plan(w => w.ContainerExclude = "*mariadb*"));

        var update = await _db.StackUpdateJobs.SingleAsync();
        Assert.Equal(("wiki", "wiki-mariadb11-1"), (update.StackName, update.KeepContainers));
        await Finish(update, JobStatus.Succeeded);
        await Tick(minutes: 1);
        Assert.Equal("Redeployed through Portainer: wiki. Host is online. Stack cloud left out (excluded, but would get a new image too: cloud-mariadb-1).", run.Items[0].Message);
    }

    [Fact]
    public async Task ExcludedContainerThatCannotBeChecked_HoldsBackTheStack()
    {
        Stack(5, "cloud", ("app", true), ("mariadb", false));
        _db.ImageChecks.Local.Single(i => i.Reference.EndsWith("mariadb:1", StringComparison.Ordinal)).RemoteDigest = null;
        var run = await StartAndTick(Plan(w => w.ContainerExclude = "*mariadb*"));
        Assert.Empty(_db.StackUpdateJobs);
        Assert.Contains("the image could not be checked: cloud-mariadb-1", run.Items[0].Message);
    }

    [Fact]
    public async Task StacksThatCannotBeRedeployed_AreNamedWithTheReason()
    {
        Stack(5, "stopped", status: 2, environment: 1, ("a", true));
        Stack(6, "tools", ("portainer", true));
        Stack(7, "away", status: 1, environment: 2, ("b", true));
        Orphan("foreign");
        var run = await StartAndTick(Plan());

        Assert.Empty(_db.StackUpdateJobs);
        var message = run.Items[0].Message!;
        Assert.Contains("stopped-a-1 (stopped in Portainer, an update would start it)", message);
        Assert.Contains("tools-portainer-1 (contains AIOPatcher or Portainer itself", message);
        Assert.Contains("away-b-1 (Portainer cannot reach the environment)", message);
        Assert.Contains("foreign (Portainer stack, not found in any connected Portainer)", message);

        _integration.Enabled = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Equal(PortainerHostStacks.Off, (await ContainerPlans.CandidatesAsync(_db, [_docker.Id], default))[_docker.Id].First(c => c.Stack?.Name == "tools").Stack!.Blocker);
    }

    /// <summary>Überall dieselbe Zahl: Container eines Stacks zählen, sobald er sich hier ausrollen lässt.</summary>
    [Fact]
    public async Task UpdatableStacks_CountAsUpdates()
    {
        Stack(5, "media", ("player", true), ("cache", true), ("proxy", false));
        Stack(6, "stopped", status: 2, environment: 1, ("a", true));
        Orphan("foreign");
        AgentContainer("nginx");
        Assert.Equal(3, (await ContainerRules.CountUpdatesAsync(_db, [_docker.Id], default))[_docker.Id]);
    }

    /// <summary>
    /// Ein Container, viele Ansichten: Host-Liste, Containers-Reiter, Plan, Sicherheitsseite und CVE-Suche müssen sich einig sein,
    /// ob es ein Update gibt und, wenn nicht, warum.
    /// </summary>
    [Fact]
    public async Task EveryView_GivesTheSameAnswer()
    {
        Stack(5, "media", ("player", true), ("proxy", false));
        Stack(6, "paused", status: 2, environment: 1, ("a", true));
        Orphan("foreign");
        AgentContainer("nginx");
        _db.CveInfos.Add(new CveInfo { Id = "CVE-2026-4242", IsKev = true });
        _db.ImageVulnerabilities.AddRange(_db.Containers.Local.Select(c => new ImageVulnerability { ImageId = c.ImageId!, CveId = "CVE-2026-4242", Package = "libfoo", FoundAt = _now }));
        await _db.SaveChangesAsync();

        string[] updates = ["media-player-1", "nginx"];
        var tab = await AIOPatcher.Server.Endpoints.HostEndpoints.ContainersAsync(_db, _docker.Id, default);
        Assert.Equal(updates, tab.Where(c => c.UpdateAvailable || (c.NewImage && c.Portainer is { Blocker: null })).Select(c => c.Name).Order());
        Assert.Equal(updates.Length, (await ContainerRules.CountUpdatesAsync(_db, [_docker.Id], default))[_docker.Id]);
        var plan = ContainerPlans.Select((await ContainerPlans.CandidatesAsync(_db, [_docker.Id], default))[_docker.Id], null, null, withStacks: true);
        Assert.Equal(updates, plan.Agent.Concat(plan.Stacks.SelectMany(s => s.Candidates)).Select(c => c.Container.Name).Order());

        var lookup = await AIOPatcher.Server.Services.Security.CveLookupService.AffectedContainersAsync("CVE-2026-4242", _db, default);
        var page = Assert.Single(await AIOPatcher.Server.Endpoints.VulnerabilityEndpoints.ListAsync(null, _db, null, default)).Containers;
        foreach (var view in new[] { lookup, page })
        {
            Assert.Equal(updates, view.Where(c => c.Update).Select(c => c.Name).Order());
            Assert.Equal(("media", null), (view.Single(c => c.Name == "media-player-1").Stack, view.Single(c => c.Name == "media-player-1").Blocker));
            Assert.Equal("stackStopped", view.Single(c => c.Name == "paused-a-1").Blocker);
            Assert.Equal("portainer", view.Single(c => c.Name == "foreign").Blocker);
            Assert.Null(view.Single(c => c.Name == "media-proxy-1").Blocker); // aktuell
        }
    }

    /// <summary>"Container aktualisieren" auf der Sicherheitsseite: Agent-Container als Job, Stacks einmal über Portainer, gesperrte gar nicht.</summary>
    [Fact]
    public async Task SecurityPage_UpdatesAgentContainersAndStacks()
    {
        Stack(5, "media", ("player", true), ("cache", true));
        Stack(6, "paused", status: 2, environment: 1, ("a", true));
        AgentContainer("nginx");
        _db.ImageVulnerabilities.AddRange(_db.Containers.Local.Select(c => new ImageVulnerability { ImageId = c.ImageId!, CveId = "CVE-2026-4242", Package = "libfoo", FoundAt = _now }));
        await _db.SaveChangesAsync();

        var result = await AIOPatcher.Server.Endpoints.VulnerabilityEndpoints.UpdateContainersCoreAsync(_db, "CVE-2026-4242", null, "admin:alice", null, default);
        Assert.Equal(["nginx"], Assert.Single(result!.Jobs).Containers);
        Assert.Equal(["media"], result.Stacks!);
        Assert.Empty(result.Skipped);
        var stack = await _db.StackUpdateJobs.SingleAsync();
        Assert.Equal((5, "admin:alice", JobStatus.Queued, null), (stack.StackId, stack.RequestedBy, stack.Status, stack.RunItemId));

        // Zweiter Klick: Beides läuft schon, nichts startet doppelt
        var again = await AIOPatcher.Server.Endpoints.VulnerabilityEndpoints.UpdateContainersCoreAsync(_db, "CVE-2026-4242", null, "admin:alice", null, default);
        Assert.Empty(again!.Jobs);
        Assert.Empty(again.Stacks!);
        Assert.Contains(again.Skipped, s => s.Reason == "media: An update for this stack is already queued or running.");
        Assert.Single(_db.StackUpdateJobs);
    }

    // --- Ablauf ---------------------------------------------------------------------------------------

    [Fact]
    public async Task FailedStack_FailsTheHost_ButTheAgentStillRuns()
    {
        Stack(5, "media", ("player", true));
        AgentContainer("nginx");
        var run = await StartAndTick(Plan());
        await Finish(await _db.StackUpdateJobs.SingleAsync(), JobStatus.Failed, "HTTP 500");
        await Tick(minutes: 1);
        var job = await _db.Jobs.SingleAsync();
        (job.Status, job.StartedAt, job.FinishedAt) = (JobStatus.Succeeded, _now, _now);
        await Tick(minutes: 1);
        Assert.Equal((RunItemStatus.Failed, "Stack media: HTTP 500. Containers updated, host is online."), (run.Items[0].Status, run.Items[0].Message));
        Assert.Equal(RunStatus.Failed, run.Status);
    }

    [Fact]
    public async Task RejectedByThePrecheck_IsSkipped_NotFailed()
    {
        Stack(5, "media", ("player", true));
        var run = await StartAndTick(Plan());
        await Finish(await _db.StackUpdateJobs.SingleAsync(), JobStatus.Rejected, "Not redeployed: all images are up to date by now.");
        await Tick(minutes: 1);
        Assert.Equal((RunItemStatus.Skipped, "Stack media: Not redeployed: all images are up to date by now."), (run.Items[0].Status, run.Items[0].Message));
        Assert.Equal("Nothing to do: 1 skipped.", run.Message);
    }

    [Fact]
    public async Task BusyHostOrStack_Waits_AndKeepsOtherPlansWaiting()
    {
        Stack(5, "media", ("player", true));
        var reboot = new PatchJob { HostId = _docker.Id, Type = JobType.Reboot, RequestedBy = "admin:test", CreatedAt = _now };
        _db.Jobs.Add(reboot);
        var run = await StartAndTick(Plan());
        Assert.Empty(_db.StackUpdateJobs);
        Assert.Equal("Waiting: another job is currently running for this host.", run.Items[0].Message);

        reboot.Status = JobStatus.Succeeded;
        var manual = new StackUpdateJob { IntegrationId = _integration.Id, StackId = 5, EnvironmentId = 1, StackName = "media", RequestedBy = "alice", Status = JobStatus.Running };
        _db.StackUpdateJobs.Add(manual);
        await Tick(minutes: 1);
        Assert.Equal("Waiting: stack media is already being updated.", run.Items[0].Message);

        await Finish(manual, JobStatus.Failed, "HTTP 500");
        await Tick(minutes: 1);
        Assert.Equal(RunItemStatus.Running, run.Items[0].Status);

        // Solange der Plan dort Stacks ausrollt: kein Patch-Job eines anderen Plans und kein Release-Upgrade, Bediener dürfen
        PatchJob Job(JobType type, string by) => new() { HostId = _docker.Id, Type = type, RequestedBy = by };
        Assert.Equal(JobPlanner.HostBusy, await JobPlanner.RefusalAsync(_db, Job(JobType.Patch, "runbook:Patchday"), default));
        Assert.Equal(JobPlanner.HostBusy, await JobPlanner.RefusalAsync(_db, Job(JobType.ReleaseUpgrade, "admin:test"), default));
        Assert.Null(await JobPlanner.RefusalAsync(_db, Job(JobType.Scan, "admin:test"), default));
    }

    [Fact]
    public async Task Cancel_WithdrawsWaitingStacks()
    {
        Stack(5, "media", ("player", true));
        Stack(6, "wiki", ("web", true));
        var run = await StartAndTick(Plan());
        var updates = await _db.StackUpdateJobs.OrderBy(j => j.StackName).ToListAsync();
        await Finish(updates[0], JobStatus.Succeeded);
        Assert.Null(await RunbookEngine.CancelAsync(_db, run, _now, default));
        await _db.SaveChangesAsync();

        await _db.Entry(updates[1]).ReloadAsync();
        Assert.Equal((JobStatus.Cancelled, "Patch plan cancelled."), (updates[1].Status, updates[1].Summary));
        Assert.Equal((RunItemStatus.Skipped, "Patch plan cancelled. Redeployed through Portainer: media."), (run.Items[0].Status, run.Items[0].Message));
    }

    [Fact]
    public async Task WindowOver_AfterTheStacks_SaysWhatIsMissing()
    {
        Stack(5, "media", ("player", true));
        AgentContainer("nginx");
        var run = await StartAndTick(Plan(), notAfter: _now.AddHours(1));
        var update = await _db.StackUpdateJobs.SingleAsync();
        Assert.Equal(run.NotAfter, update.NotAfter);
        await Finish(update, JobStatus.Succeeded);
        await Tick(minutes: 61);
        Assert.Empty(_db.Jobs);
        Assert.Equal((RunItemStatus.Skipped, "Redeployed through Portainer: media. Remaining containers not started: maintenance window over."), (run.Items[0].Status, run.Items[0].Message));
        Assert.Equal(RunStatus.Failed, run.Status);
    }

    // --- Auslöser -------------------------------------------------------------------------------------

    /// <summary>Ein zweites, gerade erst erschienenes Image im selben Stack käme sonst ohne Wartezeit mit.</summary>
    [Fact]
    public async Task Delay_AppliesToTheWholeStack()
    {
        Stack(5, "media", ("player", true), ("cache", false));
        var plan = Plan(null, new PlanTrigger(PlanTriggerKind.NewImage));
        plan.TriggerDelayHours = 24;
        await Tick();
        Assert.Single(_db.RunbookTriggerHits);

        await Tick(minutes: 23 * 60);
        Assert.Empty(_db.RunbookRuns);
        Outdate("cache"); // nach 23 Stunden auch hier ein neues Image
        await Tick(minutes: 61);
        Assert.Empty(_db.RunbookRuns);
        Assert.Contains("delay for even newer images in the same stack (media)", plan.LastWindowNote);

        await Tick(minutes: 23 * 60);
        Assert.Single(_db.RunbookRuns); // jetzt ist auch das zweite Image 24 Stunden alt
        await Tick(minutes: 1);
        Assert.Equal("media", (await _db.StackUpdateJobs.SingleAsync()).StackName);
    }

    [Fact]
    public async Task Trigger_IgnoresStacks_WhileSwitchedOff()
    {
        Stack(5, "media", ("player", true));
        var plan = Plan(w => w.IncludePortainerStacks = false, new PlanTrigger(PlanTriggerKind.NewImage));
        Assert.Empty(await ReactivePlans.MatchAsync(_db, plan, _now, default));
        plan.Waves[0].IncludePortainerStacks = true;
        await _db.SaveChangesAsync();
        Assert.Equal("media-player-1", Assert.Single(await ReactivePlans.MatchAsync(_db, plan, _now, default)).Container);
    }

    [Fact]
    public async Task MissedWindow_ReopensTheTrigger()
    {
        Stack(5, "media", ("player", true));
        var plan = Plan(null, new PlanTrigger(PlanTriggerKind.NewImage));
        await Tick();
        await Tick(minutes: 10);
        await Tick(minutes: 1);
        var run = await _db.RunbookRuns.Include(r => r.Items).SingleAsync();
        run.NotAfter = _now.AddMinutes(1);
        var update = await _db.StackUpdateJobs.SingleAsync();
        (update.Status, update.FinishedAt, update.Summary) = (JobStatus.Cancelled, _now.AddMinutes(1), "Not started: maintenance window over.");
        await Tick(minutes: 2);
        Assert.Equal((RunItemStatus.Failed, RunStatus.Failed), (run.Items[0].Status, run.Status));

        await Tick(minutes: 1);
        Assert.Equal(2, await _db.RunbookRuns.CountAsync()); // gleich noch einmal, ohne Abstand je Host: es lief ja nichts
        Assert.Equal(plan.Id, (await _db.RunbookRuns.OrderBy(r => r.CreatedAt).LastAsync()).RunbookId);
    }

    // --- Ausrollen ------------------------------------------------------------------------------------

    [Fact]
    public async Task Update_AsksTheHostForItsContainers()
    {
        Stack(5, "media", ("player", true));
        await StartAndTick(Plan());
        Serve();
        var update = await Execute();
        Assert.Equal(JobStatus.Succeeded, update.Status);
        Assert.Single(_portainer.Requests, r => r == "PUT /api/stacks/5");
        await _db.Entry(_docker).ReloadAsync();
        Assert.NotNull(_docker.ContainersRequestedAt);
    }

    [Fact]
    public async Task Precheck_StopsWhenTheExcludedContainerHasANewImageByNow()
    {
        Stack(5, "cloud", ("app", true), ("mariadb", false));
        await StartAndTick(Plan(w => w.ContainerExclude = "*mariadb*"));
        Outdate("mariadb");
        Serve();
        var update = await Execute();
        Assert.Equal((JobStatus.Rejected, "Not redeployed: cloud-mariadb-1 is excluded from the plan but would get a new image too."), (update.Status, update.Summary));
        Assert.DoesNotContain(_portainer.Requests, r => r.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Precheck_StopsWhenTheExcludedContainerWasNotCheckedJustNow()
    {
        Stack(5, "cloud", ("app", true), ("mariadb", false));
        await StartAndTick(Plan(w => w.ContainerExclude = "*mariadb*"));
        _db.ImageChecks.Local.Single(i => i.Reference.EndsWith("mariadb:1", StringComparison.Ordinal)).Error = "timeout";
        Serve();
        var update = await Execute();
        Assert.Equal(JobStatus.Rejected, update.Status);
        Assert.Contains("could not be checked", update.Summary);
        Assert.DoesNotContain(_portainer.Requests, r => r.StartsWith("PUT", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Precheck_StopsWhenSomeoneUpdatedTheStackAlready()
    {
        Stack(5, "media", ("player", true));
        await StartAndTick(Plan());
        _stacks[0] = _stacks[0] with { Containers = _stacks[0].Containers.Select(c => c with { Id = "fresh", LocalDigest = New }).ToList() };
        Serve();
        var update = await Execute();
        Assert.Equal((JobStatus.Rejected, "Not redeployed: all images are up to date by now."), (update.Status, update.Summary));
        Assert.DoesNotContain(_portainer.Requests, r => r.StartsWith("PUT", StringComparison.Ordinal));
    }

    /// <summary>Ohne Plan fehlt, wen er ausnimmt: lieber gar nicht ausrollen.</summary>
    [Fact]
    public async Task DeletedPlan_WithdrawsWaitingStacks()
    {
        Stack(5, "media", ("player", true));
        var plan = Plan();
        await StartAndTick(plan);
        Serve();
        await _db.Runbooks.Where(r => r.Id == plan.Id).ExecuteDeleteAsync();
        _db.ChangeTracker.Clear();
        var update = await Execute();
        Assert.Equal((JobStatus.Cancelled, "Not started: the patch plan was deleted."), (update.Status, update.Summary));
        Assert.Empty(_portainer.Requests);
    }

    [Fact]
    public async Task WindowAndEmergencyStop_AreRespected()
    {
        Stack(5, "media", ("player", true));
        await StartAndTick(Plan(), notAfter: _now.AddHours(1));
        Serve();
        var features = new FeatureFlags(new AIOPatcherOptions());
        await features.SetAsync(_db, Feature.AppUpdates, true, "test", default);
        await features.SetAsync(_db, Feature.Automation, false, "test", default);
        Assert.Equal(JobStatus.Queued, (await Execute(features)).Status); // Notaus: bleibt liegen

        await features.SetAsync(_db, Feature.Automation, true, "test", default);
        (await _db.StackUpdateJobs.SingleAsync()).NotAfter = DateTime.UtcNow.AddMinutes(-1);
        await _db.SaveChangesAsync();
        var update = await Execute(features);
        Assert.Equal((JobStatus.Cancelled, null), (update.Status, update.StartedAt));
        Assert.Empty(_portainer.Requests);
    }

    // --- Hilfen ---------------------------------------------------------------------------------------

    private Runbook Plan(Action<RunbookWave>? configure = null, params PlanTrigger[] triggers)
    {
        var wave = new RunbookWave { Order = 1, Name = "Docker", Scope = PatchScope.All, IncludeOthers = true, IncludePortainerStacks = true };
        configure?.Invoke(wave);
        var plan = new Runbook
        {
            Name = "Containers", Target = PlanTarget.Containers, FailurePolicy = RunbookFailurePolicy.ContinueAndReport, Waves = [wave],
            Reactive = triggers.Length > 0, TriggersEnabled = triggers.Length > 0, Triggers = ReactivePlans.Serialize(triggers), TriggerDelayHours = 0,
        };
        _db.Runbooks.Add(plan);
        _db.SaveChanges();
        return plan;
    }

    private async Task<RunbookRun> StartAndTick(Runbook plan, DateTime? notAfter = null)
    {
        var run = await RunbookEngine.StartRunAsync(_db, plan.Id, "admin:test", _now, notAfter, default);
        await _db.SaveChangesAsync();
        await Tick();
        return run;
    }

    private async Task Tick(int minutes = 0)
    {
        _now = _now.AddMinutes(minutes);
        _docker.LastSeenAt = _now.AddSeconds(1);
        await _db.SaveChangesAsync();
        await RunbookEngine.TickAsync(_db, TimeZoneInfo.Utc, _now, default, triggers: new TriggerCheck(TimeSpan.FromMinutes(10)));
    }

    private async Task Finish(StackUpdateJob update, JobStatus status, string? summary = null)
    {
        (update.Status, update.StartedAt, update.FinishedAt, update.Summary) = (status, _now, _now, summary);
        await _db.SaveChangesAsync();
    }

    private void Stack(int id, string name, params (string Service, bool Outdated)[] services) => Stack(id, name, status: 1, environment: 1, services);

    private void Stack(int id, string name, int status, int environment, params (string Service, bool Outdated)[] services)
    {
        var containers = new List<PortainerContainer>();
        foreach (var (service, outdated) in services)
        {
            var (container, image, reference) = ($"{name}-{service}-1", $"{service}:1", $"docker.io/library/{service}:1");
            containers.Add(new PortainerContainer(container, service, image, reference, Old, "running", $"id-{container}"));
            Inventory(container, image, outdated, "portainer", $"id-{container}", name, service);
        }

        _stacks.Add(new PortainerStack(id, name, 2, environment, status, false, null, null, null, containers));
        _integration.StatusJson = JsonSerializer.Serialize(
            new PortainerStatus("2.21.4", [new(1, "docker01", 2, 1, null), new(2, "away", 2, 2, null)], _stacks, _now), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        _db.SaveChanges();
    }

    /// <summary>Container eines Stacks, den keine verbundene Portainer-Instanz kennt.</summary>
    private void Orphan(string name) => Inventory(name, name + ":1", true, "portainer", "id-" + name, name, name);

    private void AgentContainer(string name) => Inventory(name, name + ":1", true, null, "id-" + name, name, name);

    private ContainerInfo Inventory(string name, string image, bool outdated, string? blocker, string id, string project, string service)
    {
        var reference = "docker.io/library/" + image;
        var container = new ContainerInfo
        {
            Host = _docker, Name = name, Image = image, Reference = reference, ImageId = "sha256:" + name, LocalDigest = Old, State = "running", SeenAt = _now, ContainerId = id,
            ComposeProject = project, ComposeService = service, ComposeFiles = blocker is null ? $"/opt/{name}/compose.yml" : "/data/compose/5/docker-compose.yml", ComposeFilesFound = blocker is null,
        };
        _db.Containers.Add(container);
        if (!_db.ImageChecks.Local.Any(i => i.Reference == reference))
        {
            _db.ImageChecks.Add(new ImageCheck { Reference = reference, RemoteDigest = outdated ? New : Old, RemoteDigestSince = _now.AddDays(-30), CheckedAt = _now });
        }

        _db.SaveChanges();
        Assert.Equal(blocker, container.UpdateBlocker);
        return container;
    }

    private void Outdate(string service)
    {
        var check = _db.ImageChecks.Local.Single(i => i.Reference == $"docker.io/library/{service}:1");
        (check.RemoteDigest, check.RemoteDigestSince) = (New, _now);
        _db.SaveChanges();
    }

    /// <summary>Portainer antwortet mit dem Stand aus <see cref="_stacks"/>.</summary>
    private void Serve()
    {
        _db.SaveChanges();
        _portainer.On("GET /api/system/status", """{"Version":"2.21.4"}""");
        _portainer.On("GET /api/endpoints", """[{"Id":1,"Name":"docker01","Type":2,"Status":1}]""");
        var stacks = new JsonArray(_stacks.Select(s => (JsonNode)new JsonObject { ["Id"] = s.Id, ["Name"] = s.Name, ["Type"] = s.Type, ["EndpointId"] = s.EnvironmentId, ["Status"] = s.Status }).ToArray());
        _portainer.On("GET /api/stacks", stacks.ToJsonString());
        foreach (var stack in stacks)
        {
            _portainer.On($"GET /api/stacks/{stack!["Id"]}", stack.ToJsonString());
            _portainer.On($"GET /api/stacks/{stack["Id"]}/file", """{"StackFileContent":"services: {}"}""");
            _portainer.On($"PUT /api/stacks/{stack["Id"]}", stack.ToJsonString());
        }

        var containers = _stacks.SelectMany(s => s.Containers.Select(c => (Stack: s, Container: c))).ToList();
        _portainer.On("GET /api/endpoints/1/docker/containers/json", new JsonArray(containers.Select(x => (JsonNode)new JsonObject
        {
            ["Id"] = x.Container.Id, ["Names"] = new JsonArray("/" + x.Container.Name), ["Image"] = x.Container.Image, ["ImageID"] = "img-" + x.Container.Name, ["State"] = "running",
            ["Labels"] = new JsonObject { ["com.docker.compose.project"] = x.Stack.Name, ["com.docker.compose.service"] = x.Container.Service },
        }).ToArray()).ToJsonString());
        _portainer.On("GET /api/endpoints/1/docker/images/json", new JsonArray(containers.Select(x => (JsonNode)new JsonObject
        {
            ["Id"] = "img-" + x.Container.Name, ["RepoTags"] = new JsonArray(x.Container.Image), ["RepoDigests"] = new JsonArray($"{x.Container.Service}@{x.Container.LocalDigest}"),
        }).ToArray()).ToJsonString());
    }

    private async Task<StackUpdateJob> Execute(FeatureFlags? features = null)
    {
        var factory = new PortainerClientFactory(_http, () => _portainer);
        var monitor = new PortainerMonitor(null!, factory, new Notifier(), new FeatureFlags(new AIOPatcherOptions()), NullLogger<PortainerMonitor>.Instance);
        var updates = new PortainerStackUpdates(null!, factory, monitor, new Notifier(), NullLogger<PortainerStackUpdates>.Instance, features) { SettleDelay = TimeSpan.Zero };
        var job = await _db.StackUpdateJobs.SingleAsync();
        await updates.RunAsync(_db, job.Id, default);
        return job;
    }

    private sealed class FakePortainer : HttpMessageHandler
    {
        private readonly Dictionary<string, string> _routes = [];
        public List<string> Requests { get; } = [];

        public void On(string route, string body) => _routes[route] = body;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var route = $"{request.Method.Method} {request.RequestUri!.AbsolutePath}";
            Requests.Add(route);
            return Task.FromResult(_routes.TryGetValue(route, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"message":"Not found"}""") });
        }
    }
}
