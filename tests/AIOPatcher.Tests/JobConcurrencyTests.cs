using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace AIOPatcher.Tests;

/// <summary>
/// Gleichzeitige Zugriffe auf Jobs: zwei Anfragen, die für denselben Host anlegen, und Abbrechen, während der Agent den Job
/// gerade abholt. Jede "Anfrage" hat ihren eigenen DbContext (wie im Server je Request), auf derselben Datenbank.
/// </summary>
public sealed class JobConcurrencyTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly ManagedHost _host;

    public JobConcurrencyTests()
    {
        L.Use("en");
        _connection.Open();
        _db = NewContext();
        _db.Database.Migrate();
        _host = new ManagedHost { Site = new Site { Name = "Homelab" }, Name = "web01", Hostname = "web01", CertificateThumbprint = Guid.NewGuid().ToString("N") };
        _db.Hosts.Add(_host);
        _db.SaveChanges();
    }

    private AppDbContext NewContext() => new(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);

    private async Task<Guid> QueueAsync(JobType type = JobType.Patch)
    {
        await using var db = NewContext();
        var job = new PatchJob { HostId = _host.Id, Type = type, RequestedBy = "admin:test" };
        db.Jobs.Add(job);
        await db.SaveChangesAsync();
        return job.Id;
    }

    [Fact]
    public async Task ParallelRequests_CreateOnlyOneActiveJobPerHost()
    {
        // Beide prüfen, bevor eine speichert (Doppelklick auf "Neu starten"): beide sehen den Host frei
        await using var first = NewContext();
        await using var second = NewContext();
        var a = await JobPlanner.PlanAsync(first, [_host.Id], JobType.Reboot, PatchScope.Security, true, "admin:a", CancellationToken.None);
        var b = await JobPlanner.PlanAsync(second, [_host.Id], JobType.Reboot, PatchScope.Security, true, "admin:b", CancellationToken.None);
        Assert.Single(a.Created);
        Assert.Single(b.Created);

        Assert.True(await JobPlanner.TrySaveAsync(first, CancellationToken.None));
        Assert.False(await JobPlanner.TrySaveAsync(second, CancellationToken.None));

        await using var check = NewContext();
        Assert.Equal("admin:a", (await check.Jobs.SingleAsync()).RequestedBy);
    }

    [Fact]
    public async Task FinishedJobs_DoNotBlockANewOne()
    {
        await using var db = NewContext();
        db.Jobs.Add(new PatchJob { HostId = _host.Id, Type = JobType.Scan, RequestedBy = "admin:x", Status = JobStatus.Succeeded });
        db.Jobs.Add(new PatchJob { HostId = _host.Id, Type = JobType.Scan, RequestedBy = "admin:x", Status = JobStatus.Cancelled });
        db.Jobs.Add(new PatchJob { HostId = _host.Id, Type = JobType.Scan, RequestedBy = "admin:x", Status = JobStatus.Queued });

        Assert.True(await JobPlanner.TrySaveAsync(db, CancellationToken.None));
    }

    [Fact]
    public async Task Cancel_AfterAgentPickedTheJobUp_LeavesItRunning()
    {
        var id = await QueueAsync();

        // Agent holt ab (eigene Anfrage) …
        await using (var agent = NewContext())
        {
            var host = await agent.Hosts.SingleAsync();
            var job = await AgentEndpoints.SelectJobAsync(agent, host, null, DateTime.UtcNow, CancellationToken.None);
            Assert.Equal(id, job!.Id);
            await agent.SaveChangesAsync();
        }

        // … während im Dashboard noch "geplant" angezeigt wird und jemand abbricht
        await using (var dashboard = NewContext())
        {
            Assert.False(await JobPlanner.TryWithdrawAsync(dashboard, id, null, DateTime.UtcNow, CancellationToken.None));
        }

        // Bleibt "Running": nur so nimmt der Server das Ergebnis des Agents später an (früher: "abgebrochen", Ergebnis mit 409 verworfen)
        await using var check = NewContext();
        var stored = await check.Jobs.SingleAsync();
        Assert.Equal(JobStatus.Running, stored.Status);
        Assert.Null(stored.FinishedAt);
    }

    [Fact]
    public async Task Agent_DoesNotGetAJobCancelledAfterItWasRead()
    {
        var id = await QueueAsync();
        await using var agent = NewContext();
        var stale = await agent.Jobs.SingleAsync(); // vom Agent-Request schon als "geplant" gelesen

        await using (var dashboard = NewContext())
        {
            Assert.True(await JobPlanner.TryWithdrawAsync(dashboard, id, "cancelled by test", DateTime.UtcNow, CancellationToken.None));
        }

        Assert.False(await JobPlanner.TryClaimAsync(agent, stale, DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(JobStatus.Cancelled, stale.Status); // Stand neu geladen, wird nicht überschrieben
        await agent.SaveChangesAsync();

        await using var check = NewContext();
        var stored = await check.Jobs.SingleAsync();
        Assert.Equal(JobStatus.Cancelled, stored.Status);
        Assert.Equal("cancelled by test", stored.Summary);
    }

    [Fact]
    public async Task Withdraw_KeepsSummary_WhenNoneGiven_AndDropsTheSecret()
    {
        await using (var db = NewContext())
        {
            db.Jobs.Add(new PatchJob { HostId = _host.Id, Type = JobType.SystemChange, RequestedBy = "admin:x", Summary = "User alice: password", ProtectedSecret = "secret" });
            await db.SaveChangesAsync();
        }

        await using (var db = NewContext())
        {
            Assert.True(await JobPlanner.TryWithdrawAsync(db, (await db.Jobs.SingleAsync()).Id, null, DateTime.UtcNow, CancellationToken.None));
        }

        await using var check = NewContext();
        var job = await check.Jobs.SingleAsync();
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal("User alice: password", job.Summary);
        Assert.Null(job.ProtectedSecret);
        Assert.NotNull(job.FinishedAt);
    }

    [Fact]
    public async Task MissedWindow_DoesNotCancelAJobTheAgentJustTook()
    {
        await using (var db = NewContext())
        {
            db.Jobs.Add(new PatchJob { HostId = _host.Id, Type = JobType.Patch, RequestedBy = AutoPatchScheduler.Actor, Status = JobStatus.Running, NotAfter = DateTime.UtcNow.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }

        await using var scheduler = NewContext();
        Assert.Equal(0, await AutoPatchScheduler.RunOnceAsync(scheduler, DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(JobStatus.Running, (await NewContext().Jobs.SingleAsync()).Status);
    }

    [Fact]
    public async Task Migration_ResolvesExistingDuplicates_BeforeAddingTheIndex()
    {
        // Datenbank auf dem Stand vor dem Index, mit Doppelungen wie aus parallelen Anfragen
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();

        // Host über das Modell anlegen, solange die Datenbank vollständig ist, und erst danach auf den alten Stand
        // zurückgehen: sonst scheitert der Test an jeder Host-Spalte, die später dazukommt.
        await migrator.MigrateAsync();
        var host = new ManagedHost { Site = new Site { Name = "Homelab" }, Name = "web01", Hostname = "web01", CertificateThumbprint = "x" };
        db.Hosts.Add(host);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        await migrator.MigrateAsync("20261201122021_ReleaseChannel");

        // Jobs mit SQL anlegen, nicht über das Modell: die Datenbank steht hier auf einem alten Stand, das Modell kennt
        // aber schon Spalten späterer Migrationen (sonst scheitert der Test bei jeder neuen Job-Spalte).
        var t0 = new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc);
        const string columns = "INSERT INTO Jobs (Id, HostId, Type, Scope, AllowReboot, Status, RemoveOldKernels, RequestedBy, CreatedAt, RebootPerformed";
        async Task JobAsync(JobStatus status, int minutes, string by)
        {
            // Laufende Jobs haben eine Startzeit, wartende nicht (die Spalte bleibt dann einfach weg).
            if (status == JobStatus.Running)
            {
                await db.Database.ExecuteSqlRawAsync($"{columns}, StartedAt) VALUES ({{0}}, {{1}}, 'Patch', 'Security', 0, {{2}}, 0, {{3}}, {{4}}, 0, {{5}})",
                    Guid.NewGuid(), host.Id, status.ToString(), by, t0.AddMinutes(minutes), t0.AddMinutes(minutes + 1));
            }
            else
            {
                await db.Database.ExecuteSqlRawAsync($"{columns}) VALUES ({{0}}, {{1}}, 'Patch', 'Security', 0, {{2}}, 0, {{3}}, {{4}}, 0)",
                    Guid.NewGuid(), host.Id, status.ToString(), by, t0.AddMinutes(minutes));
            }
        }

        await JobAsync(JobStatus.Running, 0, "old-running");
        await JobAsync(JobStatus.Running, 5, "new-running");
        await JobAsync(JobStatus.Queued, 1, "queued-a");
        await JobAsync(JobStatus.Queued, 2, "queued-b");
        await JobAsync(JobStatus.Succeeded, 3, "done");

        await migrator.MigrateAsync();

        var jobs = await db.Jobs.AsNoTracking().ToDictionaryAsync(j => j.RequestedBy, j => j.Status);
        Assert.Equal(JobStatus.Running, jobs["new-running"]);
        Assert.Equal(JobStatus.Failed, jobs["old-running"]);
        Assert.Equal(JobStatus.Cancelled, jobs["queued-a"]);
        Assert.Equal(JobStatus.Cancelled, jobs["queued-b"]);
        Assert.Equal(JobStatus.Succeeded, jobs["done"]);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
