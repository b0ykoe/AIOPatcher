using System.Security.Claims;
using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Die Upgrade-Schlange: Der Server arbeitet sie ab, nicht der Browser. Ein Host nach dem anderen, Snapshot zuerst,
/// und nach einem Fehler bleibt der Rest des Stapels stehen. Die Zeit wird übergeben, damit Zeitraum und Pause ohne
/// Warten prüfbar sind.
/// </summary>
public sealed class ReleaseUpgradeQueueTests : IDisposable
{
    private static readonly DateTime Start = new(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };
    private readonly Integration _pve = new() { Name = "pve", Type = IntegrationType.Proxmox, ProtectedSecret = "x", BaseUrl = "https://pve:8006" };
    private readonly AIOPatcherOptions _options = new();
    private readonly FeatureFlags _features;
    private readonly ScanSchedule _schedule = new();
    private readonly FakePreparation _prep = new();
    private readonly ClaimsPrincipal _admin = new(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));
    private DateTime _now = Start;

    public ReleaseUpgradeQueueTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _features = new FeatureFlags(_options);
        _features.SetAsync(_db, Feature.ReleaseUpgrades, true, "admin:test", CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // --- Aufbau ------------------------------------------------------------------------------------

    private ManagedHost Host(string name, bool releaseModule = true, bool mapped = true) => new()
    {
        Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, OsFamily = OsFamily.Linux,
        OsName = "Debian GNU/Linux 12 (bookworm)", OsVersion = "12", LastSeenAt = _now,
        Integration = mapped ? _pve : null,
        ExternalId = mapped ? $"pve/qemu/{name.GetHashCode() % 100 + 100}" : null,
        ReportedModules = JsonSerializer.Serialize<List<ModuleInfo>>(
        [
            new(AgentModules.System, true, false, [ModuleActions.Describe]),
            .. releaseModule
                ? new[] { new ModuleInfo(AgentModules.Release, true, false, [ModuleActions.Check, ModuleActions.Upgrade]) }
                : [],
        ], ModuleJson.Default.ListModuleInfo),
    };

    private Task ReadyAsync(ManagedHost host, string target = "trixie", string codename = "bookworm", string version = "12") =>
        ReleaseServerModule.StoreAsync(_db, host.Id, new ReleaseReadinessReport("debian", codename, version, target,
            ReleaseReadinessReport.Methods.Apt, true, [], _now), CancellationToken.None);

    /// <summary>Hosts einstellen, wie der Dialog es tut (mit dem Ziel, das dort stand).</summary>
    private async Task<OsInventoryEndpoints.QueuedUpgradesDto> QueueAsync(DateTime? startAfter = null, DateTime? notAfter = null, params ManagedHost[] hosts)
    {
        var request = new OsInventoryEndpoints.QueueUpgradesRequest(
            hosts.Select(h => new OsInventoryEndpoints.QueuedHost(h.Id, "trixie")).ToList(), startAfter, notAfter);
        var result = await OsInventoryEndpoints.QueueUpgrades(request, _admin, _db, _features, _schedule,
            new AuditLog(_db, new Microsoft.AspNetCore.Http.HttpContextAccessor()), CancellationToken.None);
        return Assert.IsType<Ok<OsInventoryEndpoints.QueuedUpgradesDto>>(result).Value!;
    }

    private async Task TickAsync(int minutes = 1)
    {
        _now += TimeSpan.FromMinutes(minutes);
        _db.ChangeTracker.Clear();
        await ReleaseUpgradeQueue.TickAsync(_db, _features, _now, CancellationToken.None, _prep);
    }

    private Task<List<ReleaseUpgradeQueueItem>> ItemsAsync() =>
        _db.ReleaseUpgradeQueue.AsNoTracking().OrderBy(i => i.Order).ToListAsync();

    /// <summary>Den Job eines Eintrags beenden, wie der Agent es meldet.</summary>
    private async Task FinishJobAsync(ReleaseUpgradeQueueItem item, JobStatus status, string summary = "Upgraded to trixie.")
    {
        var job = await _db.Jobs.SingleAsync(j => j.Id == item.JobId);
        job.Status = status;
        job.FinishedAt = _now;
        job.Summary = summary;
        await _db.SaveChangesAsync();
    }

    // --- Ablauf ------------------------------------------------------------------------------------

    [Fact]
    public async Task Queue_TakesTheSnapshotFirst_AndWorksOneHostAtATime()
    {
        var first = Host("aa-web");
        var second = Host("zz-db");
        _db.Hosts.AddRange(first, second);
        await _db.SaveChangesAsync();
        await ReadyAsync(first);
        await ReadyAsync(second);

        var queued = await QueueAsync(hosts: [first, second]);
        Assert.Equal(2, queued.Queued);
        Assert.Empty(queued.Skipped);
        Assert.Empty(await _db.Jobs.ToListAsync()); // Das Einstellen selbst legt keinen Job an

        // Erster Takt: Snapshot des ersten Hosts läuft, der zweite wartet, und es gibt noch keinen Job.
        await TickAsync();
        var items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Snapshotting, items[0].Status);
        Assert.Equal(UpgradeQueueStatus.Waiting, items[1].Status);
        Assert.Single(_prep.Snapshots);
        Assert.StartsWith(SnapshotNames.Prefix, _prep.Snapshots[0]);
        Assert.Contains("release upgrade to trixie", _prep.Descriptions[0]);
        Assert.Empty(await _db.Jobs.ToListAsync());

        // Snapshot fertig: jetzt entsteht der Job – und nur für diesen Host.
        _prep.NextState = ProviderTaskState.Succeeded;
        await TickAsync();
        items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Running, items[0].Status);
        Assert.Equal(UpgradeQueueStatus.Waiting, items[1].Status);
        var job = Assert.Single(await _db.Jobs.ToListAsync());
        Assert.Equal(JobType.ReleaseUpgrade, job.Type);
        Assert.Equal(first.Id, job.HostId);
        Assert.Contains("trixie", job.Summary);
        Assert.Single(_prep.Snapshots); // der zweite Host wird noch nicht angefasst

        // Job des ersten Hosts durch: der zweite beginnt.
        await FinishJobAsync(items[0], JobStatus.Succeeded);
        await TickAsync();
        items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Succeeded, items[0].Status);
        Assert.Equal("Upgraded to trixie.", items[0].Message);
        Assert.Equal(UpgradeQueueStatus.Snapshotting, items[1].Status);
        Assert.Equal(2, _prep.Snapshots.Count);
    }

    [Fact]
    public async Task Queue_StopsTheRestOfTheBatch_WhenAHostFails()
    {
        var first = Host("aa-web");
        var second = Host("zz-db");
        _db.Hosts.AddRange(first, second);
        await _db.SaveChangesAsync();
        await ReadyAsync(first);
        await ReadyAsync(second);
        await QueueAsync(hosts: [first, second]);

        _prep.NextState = ProviderTaskState.Succeeded;
        await TickAsync();
        await TickAsync();
        var items = await ItemsAsync();
        await FinishJobAsync(items[0], JobStatus.Failed, "full-upgrade exited with code 100.");

        await TickAsync();

        items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Failed, items[0].Status);
        Assert.Equal(UpgradeQueueStatus.Cancelled, items[1].Status);
        Assert.Contains("failed", items[1].Message);
        Assert.Single(_prep.Snapshots); // vom zweiten Host wurde kein Snapshot angelegt
    }

    [Fact]
    public async Task Queue_FailsTheHost_WhenTheSnapshotDoesNot()
    {
        var host = Host("web");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        await ReadyAsync(host);
        await QueueAsync(hosts: [host]);

        _prep.NextState = ProviderTaskState.Failed;
        await TickAsync();
        await TickAsync();

        var item = Assert.Single(await ItemsAsync());
        Assert.Equal(UpgradeQueueStatus.Failed, item.Status);
        Assert.Contains("snapshot failed", item.Message);
        Assert.Empty(await _db.Jobs.ToListAsync()); // ohne Snapshot kein Job
    }

    [Fact]
    public async Task Queue_WaitsForTheSetTime_AndStopsBeginningAfterTheWindow()
    {
        var host = Host("web");
        var late = Host("late");
        _db.Hosts.AddRange(host, late);
        await _db.SaveChangesAsync();
        await ReadyAsync(host);
        await ReadyAsync(late);
        await QueueAsync(_now.AddHours(2), _now.AddHours(3), host, late);

        // Noch nicht an der Zeit: niemand wird angefasst.
        await TickAsync(30);
        Assert.All(await ItemsAsync(), i => Assert.Equal(UpgradeQueueStatus.Waiting, i.Status));
        Assert.Empty(_prep.Snapshots);

        // Zeitpunkt erreicht: der erste beginnt.
        await TickAsync(100);
        var items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Snapshotting, items[0].Status);

        // Zeitraum vorbei, während der erste noch im Snapshot steht: Der zweite wird nicht mehr begonnen.
        await TickAsync(55);
        items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Snapshotting, items[0].Status); // was läuft, läuft weiter
        Assert.Equal(UpgradeQueueStatus.Expired, items[1].Status);
        Assert.Contains("window was over", items[1].Message);
    }

    [Fact]
    public async Task Queue_HoldsDuringAPatchFreeze()
    {
        var host = Host("web");
        _db.Hosts.Add(host);
        _db.PatchFreezes.Add(new PatchFreeze
        {
            Name = "Jahreswechsel", SiteId = _site.Id, StartsAt = _now.AddMinutes(-10), EndsAt = _now.AddHours(1), CreatedBy = "admin:test",
        });
        await _db.SaveChangesAsync();
        await ReadyAsync(host);
        await QueueAsync(hosts: [host]);

        await TickAsync();
        var item = Assert.Single(await ItemsAsync());
        Assert.Equal(UpgradeQueueStatus.Waiting, item.Status);
        Assert.Contains("freeze", item.Message);
        Assert.Empty(_prep.Snapshots);

        // Pause vorbei: die Reihe läuft weiter, nichts ist verloren.
        await TickAsync(90);
        item = Assert.Single(await ItemsAsync());
        Assert.Equal(UpgradeQueueStatus.Snapshotting, item.Status);
    }

    [Fact]
    public async Task Queue_SkipsAHostWhoseTargetChanged_AndCarriesOnWithTheNext()
    {
        var changed = Host("aa-changed");
        var fine = Host("zz-fine");
        _db.Hosts.AddRange(changed, fine);
        await _db.SaveChangesAsync();
        await ReadyAsync(changed);
        await ReadyAsync(fine);
        await QueueAsync(hosts: [changed, fine]);

        // Zwischen Einstellen und Reihe hat der Host neu geprüft: anderes Ziel (hier: er stand noch auf bullseye).
        await ReadyAsync(changed, "bookworm", "bullseye", "11");

        await TickAsync();

        var items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Skipped, items[0].Status);
        Assert.Contains("target changed", items[0].Message);
        Assert.Equal(UpgradeQueueStatus.Snapshotting, items[1].Status); // der Stapel läuft weiter
    }

    [Fact]
    public async Task Queue_BeginsNothing_WhileTheEmergencyStopIsPulled()
    {
        var host = Host("web");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        await ReadyAsync(host);
        await QueueAsync(hosts: [host]);
        await _features.SetAsync(_db, Feature.Automation, false, "admin:test", CancellationToken.None);

        await TickAsync();
        Assert.Equal(UpgradeQueueStatus.Waiting, Assert.Single(await ItemsAsync()).Status);
        Assert.Empty(_prep.Snapshots);

        // Notaus wieder frei: die Reihe läuft weiter.
        await _features.SetAsync(_db, Feature.Automation, true, "admin:test", CancellationToken.None);
        await TickAsync();
        Assert.Equal(UpgradeQueueStatus.Snapshotting, Assert.Single(await ItemsAsync()).Status);
    }

    // --- Einstellen und Abbrechen --------------------------------------------------------------------

    [Fact]
    public async Task Queueing_LeavesOutWhatIsNotAllowed_WithAReason()
    {
        var ready = Host("ready");
        var oldAgent = Host("old-agent", releaseModule: false);
        var unmapped = Host("unmapped", mapped: false);
        var unchecked_ = Host("never-checked");
        _db.Hosts.AddRange(ready, oldAgent, unmapped, unchecked_);
        await _db.SaveChangesAsync();
        await ReadyAsync(ready);
        await ReadyAsync(oldAgent);
        await ReadyAsync(unmapped);

        var queued = await QueueAsync(hosts: [ready, oldAgent, unmapped, unchecked_]);

        Assert.Equal(1, queued.Queued);
        Assert.Equal(3, queued.Skipped.Count);
        Assert.Equal(ready.Id, Assert.Single(await ItemsAsync()).HostId);

        // Zweimal einstellen geht nicht: Der Host steht schon in der Schlange.
        var again = await QueueAsync(hosts: [ready]);
        Assert.Equal(0, again.Queued);
        Assert.Contains("queue", Assert.Single(again.Skipped).Reason);
    }

    [Fact]
    public async Task Cancelling_TakesWaitingHostsOut_AndLeavesWhatIsAlreadyRunning()
    {
        var running = Host("aa-running");
        var waiting = Host("zz-waiting");
        _db.Hosts.AddRange(running, waiting);
        await _db.SaveChangesAsync();
        await ReadyAsync(running);
        await ReadyAsync(waiting);
        await QueueAsync(hosts: [running, waiting]);
        await TickAsync(); // der erste Host ist unterwegs

        var audit = new AuditLog(_db, new Microsoft.AspNetCore.Http.HttpContextAccessor());
        await OsInventoryEndpoints.CancelQueued(null, _admin, _db, audit, CancellationToken.None);

        var items = await ItemsAsync();
        Assert.Equal(UpgradeQueueStatus.Snapshotting, items[0].Status); // läuft weiter
        Assert.Equal(UpgradeQueueStatus.Cancelled, items[1].Status);
        Assert.Contains("admin", items[1].Message);

        // Und danach beginnt auch kein abgebrochener Host mehr.
        _prep.NextState = ProviderTaskState.Succeeded;
        await TickAsync();
        var item = (await ItemsAsync())[0];
        await FinishJobAsync(item, JobStatus.Succeeded);
        await TickAsync();
        Assert.Single(_prep.Snapshots);
    }
}
