using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Warteschlange je Host: Weitere Jobs stellen sich hinten an, der Agent bekommt immer nur einen. Nichts doppelt, und
/// Patch-Pläne und Release-Upgrades brauchen weiterhin einen freien Host.
/// </summary>
public sealed class JobQueueTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly ManagedHost _host;
    private DateTime _clock = new(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

    public JobQueueTests()
    {
        L.Use("en");
        _connection.Open();
        _db = NewContext();
        _db.Database.Migrate();
        _host = new ManagedHost { Site = new Site { Name = "Homelab" }, Name = "web01", Hostname = "web01", CertificateThumbprint = "x" };
        _db.Hosts.Add(_host);
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);

    private PatchJob New(JobType type, string? packages = null, string? payload = null, string by = "admin:test", bool reboot = false) => new()
    {
        HostId = _host.Id, Type = type, RequestedBy = by, Packages = packages, Payload = payload, AllowReboot = reboot,
        CreatedAt = _clock = _clock.AddSeconds(1),
    };

    private PatchJob Manage(string op, string container) =>
        New(JobType.ContainerManage, container, JsonSerializer.Serialize(new ContainerManageRequest(op, [container]), PullJsonContext.Default.ContainerManageRequest));

    private PatchJob Change(SystemChange change, string? secret = null)
    {
        var job = New(JobType.SystemChange, payload: JsonSerializer.Serialize(change, AgentJsonContext.Default.SystemChange));
        job.ProtectedSecret = secret;
        return job;
    }

    /// <summary>Anstellen wie eine eigene Anfrage; null = angenommen, sonst der Grund.</summary>
    private async Task<string?> Queue(PatchJob job)
    {
        await using var db = NewContext();
        db.Jobs.Add(job);
        return await JobPlanner.SaveAsync(db, CancellationToken.None);
    }

    /// <summary>Der Agent holt den nächsten Job ab.</summary>
    private async Task<PatchJob?> Poll()
    {
        await using var db = NewContext();
        var job = await AgentEndpoints.SelectJobAsync(db, await db.Hosts.SingleAsync(), null, _clock, CancellationToken.None);
        await db.SaveChangesAsync();
        return job;
    }

    private async Task Finish(PatchJob job, JobStatus status = JobStatus.Succeeded)
    {
        await using var db = NewContext();
        await db.Jobs.Where(j => j.Id == job.Id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, status).SetProperty(j => j.FinishedAt, _clock));
    }

    [Fact]
    public async Task Jobs_RunOneAfterTheOther_InTheirOrder_AlsoAfterAFailure()
    {
        var patch = New(JobType.Patch);
        var update = New(JobType.ContainerUpdate, "web");
        var reboot = New(JobType.Reboot, reboot: true);
        Assert.Null(await Queue(patch));
        Assert.Null(await Queue(update));
        Assert.Null(await Queue(reboot));

        Assert.Equal(patch.Id, (await Poll())!.Id);
        await Finish(patch, JobStatus.Failed);
        Assert.Equal(update.Id, (await Poll())!.Id);
        Assert.Equal(1, await _db.Jobs.CountAsync(j => j.Status == JobStatus.Running));
        await Finish(update);
        Assert.Equal(reboot.Id, (await Poll())!.Id);
        await Finish(reboot);
        Assert.Null(await Poll());
    }

    [Fact]
    public async Task LostJob_DoesNotBlockTheNextOne()
    {
        // Agent abgestürzt: meldet sich ohne laufenden Job, dahinter wartet der nächste
        var lost = New(JobType.Patch);
        var next = New(JobType.Scan);
        await Queue(lost);
        await Queue(next);
        await Poll();

        Assert.Equal(next.Id, (await Poll())!.Id);
        Assert.Equal(JobStatus.Failed, (await _db.Jobs.AsNoTracking().SingleAsync(j => j.Id == lost.Id)).Status);
    }

    [Fact]
    public async Task TwoPollsAtOnce_NeverRunTwoJobs()
    {
        await Queue(New(JobType.Patch));
        var second = New(JobType.Scan);
        await Queue(second);
        await Poll();

        await using var db = NewContext();
        Assert.False(await JobPlanner.TryClaimAsync(db, await db.Jobs.SingleAsync(j => j.Id == second.Id), _clock, CancellationToken.None));
        Assert.Equal(JobStatus.Queued, (await _db.Jobs.AsNoTracking().SingleAsync(j => j.Id == second.Id)).Status);
    }

    [Fact]
    public async Task TheSameJob_IsNotQueuedTwice_WhetherItWaitsOrRuns()
    {
        Assert.Null(await Queue(New(JobType.Reboot, reboot: true)));
        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(New(JobType.Reboot, reboot: true)));

        await Poll();
        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(New(JobType.Reboot, reboot: true)));
        Assert.Equal(1, await _db.Jobs.CountAsync());
    }

    [Fact]
    public async Task OtherSettings_AreAnotherJob()
    {
        Assert.Null(await Queue(New(JobType.Patch)));
        Assert.Null(await Queue(New(JobType.Patch, reboot: true)));
    }

    [Fact]
    public async Task StopStartStop_IsPossible_ButNotTwoStopsInARow()
    {
        Assert.Null(await Queue(Manage(ContainerOps.Stop, "web")));
        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(Manage(ContainerOps.Stop, "web")));
        Assert.Null(await Queue(Manage(ContainerOps.Stop, "db")));
        Assert.Null(await Queue(Manage(ContainerOps.Start, "web")));
        Assert.Null(await Queue(Manage(ContainerOps.Stop, "web")));
    }

    [Fact]
    public async Task ContainerUpdates_AlreadyCoveredByAnOpenJob_AreNotQueuedAgain()
    {
        Assert.Null(await Queue(New(JobType.ContainerUpdate, "web,db")));
        Assert.Null(await Queue(New(JobType.ContainerUpdate, "cache")));

        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(New(JobType.ContainerUpdate, "db")));
        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(New(JobType.ContainerUpdate, "db,cache")));
        Assert.Null(await Queue(New(JobType.ContainerUpdate, "db,mail")));

        // Ein Update-Skript ist etwas anderes als das Image desselben Containers, aber auch nur einmal nötig
        Assert.Null(await Queue(New(JobType.ContainerUpdate, "web", "{\"recipe\":\"mailcow\"}")));
        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(New(JobType.ContainerUpdate, "web", "{\"recipe\":\"mailcow\"}")));
    }

    [Fact]
    public async Task PasswordChanges_AreNeverTheSameJob()
    {
        var password = new SystemChange(SystemChangeKind.UserSetPassword, UserName: "alice");
        Assert.Null(await Queue(Change(password, "first")));
        Assert.Null(await Queue(Change(password, "second")));

        var locked = new SystemChange(SystemChangeKind.UserLock, UserName: "alice");
        Assert.Null(await Queue(Change(locked)));
        Assert.Equal(JobPlanner.AlreadyQueued, await Queue(Change(locked)));
    }

    [Fact]
    public async Task ReleaseUpgrade_NeedsAFreeHost_AndNothingQueuesBehindIt()
    {
        var scan = New(JobType.Scan);
        await Queue(scan);
        Assert.Equal(JobPlanner.HostBusy, await Queue(New(JobType.ReleaseUpgrade)));

        await Poll();
        await Finish(scan);
        Assert.Null(await Queue(New(JobType.ReleaseUpgrade)));
        Assert.Equal(JobPlanner.UpgradeRunning, await Queue(New(JobType.Scan)));
        Assert.True(await JobPlanner.UpgradeInProgressAsync(_db, _host.Id, CancellationToken.None));
    }

    [Fact]
    public async Task SnapshotBeforeAReleaseUpgrade_AlreadyKeepsTheHostFree()
    {
        var item = new ReleaseUpgradeQueueItem { HostId = _host.Id, HostName = _host.Name, Target = "x", Method = "apt", Channel = "stable", RequestedBy = "admin:test", Status = UpgradeQueueStatus.Snapshotting };
        _db.ReleaseUpgradeQueue.Add(item);
        await _db.SaveChangesAsync();

        Assert.Equal(JobPlanner.UpgradeRunning, await Queue(New(JobType.Patch)));
        Assert.Null(await Queue(New(JobType.ReleaseUpgrade))); // der Job zu genau diesem Snapshot

        // Job fertig, der Eintrag wird erst beim nächsten Takt abgeschlossen: "Jetzt neu starten" geht sofort
        await Finish((await Poll())!);
        item.Status = UpgradeQueueStatus.Running;
        await _db.SaveChangesAsync();
        Assert.Null(await Queue(New(JobType.Reboot, reboot: true)));
    }

    [Fact]
    public async Task PatchPlans_WaitForAFreeHost_InsteadOfQueueing()
    {
        await Queue(New(JobType.Scan));
        await using var db = NewContext();

        var plan = await JobPlanner.PlanAsync(db, [_host.Id], JobType.Patch, PatchScope.Security, false, "runbook:Weekly", CancellationToken.None);

        Assert.Empty(plan.Created);
        Assert.Equal(JobPlanner.HostBusy, Assert.Single(plan.Skipped).Reason);
    }

    [Fact]
    public async Task TwoPlansInTheSameTick_OnlyOneGetsTheHost()
    {
        await using var db = NewContext();
        Assert.Single((await JobPlanner.PlanAsync(db, [_host.Id], JobType.Patch, PatchScope.Security, false, "runbook:A", CancellationToken.None)).Created);
        Assert.Empty((await JobPlanner.PlanAsync(db, [_host.Id], JobType.Patch, PatchScope.All, false, "runbook:B", CancellationToken.None)).Created);

        Assert.True(await JobPlanner.TrySaveAsync(db, CancellationToken.None));
        Assert.Equal("runbook:A", (await _db.Jobs.SingleAsync()).RequestedBy);
    }

    [Fact]
    public async Task AWaitingPlanJob_DoesNotKeepAnOperatorFromPatching()
    {
        // Der Job des Plans kann liegen bleiben (Notaus); der Bediener will trotzdem jetzt patchen
        Assert.Null(await Queue(New(JobType.Patch, by: "runbook:Weekly")));
        Assert.Null(await Queue(New(JobType.Patch)));
    }

    [Fact]
    public async Task RefusedJob_LeavesNothingBehind()
    {
        await Queue(New(JobType.Scan));
        await using var db = NewContext();
        db.Jobs.Add(New(JobType.Scan));
        db.AuditEntries.Add(new AuditEntry { Actor = "admin:test", Action = "job.created", Details = "x" });

        Assert.Equal(JobPlanner.AlreadyQueued, await JobPlanner.SaveAsync(db, CancellationToken.None));
        await db.SaveChangesAsync();

        Assert.Equal(1, await _db.Jobs.CountAsync());
        Assert.Equal(0, await _db.AuditEntries.CountAsync());
    }

    [Fact]
    public async Task WaitingJob_KnowsWhatComesBeforeIt()
    {
        var running = New(JobType.Patch);
        var next = New(JobType.Scan);
        var last = New(JobType.Reboot, reboot: true);
        foreach (var job in new[] { running, next, last })
        {
            await Queue(job);
        }

        await Poll();
        var rows = await JobEndpoints.Project(_db.Jobs).ToDictionaryAsync(j => j.Id);

        Assert.Equal((0, 1, 2), (rows[running.Id].Ahead, rows[next.Id].Ahead, rows[last.Id].Ahead));
        Assert.Equal([running.Id, next.Id], (await JobEndpoints.AheadAsync(_db, rows[last.Id], CancellationToken.None)).Select(j => j.Id));
        Assert.Empty(await JobEndpoints.AheadAsync(_db, rows[running.Id], CancellationToken.None));
    }

    [Fact]
    public async Task ReopenedDialog_FindsTheReadJobItAlreadyAskedFor()
    {
        PatchJob Read(string project, string by = "admin:test") =>
            New(JobType.ContainerManage, project, JsonSerializer.Serialize(new ContainerManageRequest(ContainerOps.ReadCompose, Project: project), PullJsonContext.Default.ContainerManageRequest), by);

        var asked = Read("blog");
        await Queue(asked);

        Assert.Equal(asked.Id, await ContainerManagementEndpoints.SameRequestAsync(_db, Read("blog"), CancellationToken.None));
        Assert.Null(await ContainerManagementEndpoints.SameRequestAsync(_db, Read("shop"), CancellationToken.None));
        Assert.Null(await ContainerManagementEndpoints.SameRequestAsync(_db, Read("blog", "admin:other"), CancellationToken.None)); // das Ergebnis gibt es nur einmal
        await Poll();
        await Finish(asked);
        Assert.Null(await ContainerManagementEndpoints.SameRequestAsync(_db, Read("blog"), CancellationToken.None));
    }
}
