using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Notifications;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Arbeitet die Upgrade-Schlange ab: Host für Host Snapshot anlegen, auf ihn warten, Job erstellen, dessen Ergebnis
/// abwarten – und erst dann der nächste. Vorher lag das im Browser: Wer den Tab zumachte, ließ den Rest des Stapels
/// liegen, und die Jobs aller Hosts entstanden sofort, liefen also gleichzeitig.
/// <para>
/// Es ist immer nur ein Release-Upgrade unterwegs, über alle Stapel hinweg. Scheitert ein Host, bleibt der Rest
/// seines Stapels stehen (<see cref="UpgradeQueueStatus.Cancelled"/>): Beim riskantesten Eingriff des Werkzeugs soll
/// jemand hinsehen, bevor es weitergeht.
/// </para>
/// <para>
/// Die Logik ist statisch und bekommt die Zeit übergeben, damit sie ohne Hypervisor und ohne Warten testbar ist.
/// </para>
/// </summary>
public sealed class ReleaseUpgradeQueue(IServiceScopeFactory scopes, Notifier notifier, FeatureFlags features, ILogger<ReleaseUpgradeQueue> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(15);

    /// <summary>So lange darf ein Snapshot dauern; Hetzner-Snapshots großer Server brauchen etwas.</summary>
    public static readonly TimeSpan SnapshotTimeout = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Die Schlange ändert immer nur einer: dieser Takt oder eine Aktion aus dem Dashboard (Einstellen, Abbrechen).
    /// Sonst legt ein Takt, der einen Eintrag noch als wartend gelesen hat, nach dem Abbrechen doch noch einen
    /// Snapshot an. Ein Server-Prozess je Datenbank, daher reicht eine Sperre im Prozess.
    /// </summary>
    private static readonly SemaphoreSlim QueueLock = new(1, 1);

    public static async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await QueueLock.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            QueueLock.Release();
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await TickAsync(db, features, DateTime.UtcNow, stoppingToken,
                    scope.ServiceProvider.GetRequiredService<IRunbookPreparation>(), notifier);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Release upgrade queue failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public static Task TickAsync(AppDbContext db, FeatureFlags features, DateTime now, CancellationToken ct, IRunbookPreparation preparation,
        Notifier? notifier = null) =>
        ExclusiveAsync(async () =>
        {
            await TickCoreAsync(db, features, now, ct, preparation, notifier);
            return true;
        }, ct);

    private static async Task TickCoreAsync(AppDbContext db, FeatureFlags features, DateTime now, CancellationToken ct, IRunbookPreparation preparation,
        Notifier? notifier)
    {
        var open = await db.ReleaseUpgradeQueue
            .Include(i => i.Host).ThenInclude(h => h!.Integration)
            .Where(i => i.Status == UpgradeQueueStatus.Waiting || i.Status == UpgradeQueueStatus.Snapshotting || i.Status == UpgradeQueueStatus.Running)
            .OrderBy(i => i.CreatedAt).ThenBy(i => i.Order)
            .ToListAsync(ct);
        if (open.Count == 0)
        {
            return;
        }

        // 1) Was unterwegs ist, auswerten: Snapshot fertig? Job durch? Beide Gruppen vorher festhalten – sonst
        // fällt ein Eintrag, dessen Snapshot gerade fertig wurde, noch in dieselbe Runde der Job-Prüfung, und sein
        // Job ist dort noch nicht gespeichert.
        var snapshotting = open.Where(i => i.Status == UpgradeQueueStatus.Snapshotting).ToList();
        var running = open.Where(i => i.Status == UpgradeQueueStatus.Running).ToList();
        foreach (var item in snapshotting)
        {
            await PollSnapshotAsync(db, item, preparation, now, ct);
        }

        foreach (var item in running)
        {
            await PollJobAsync(db, item, now, ct);
        }

        // 2) Zeitraum vorbei, bevor der Host an die Reihe kam
        foreach (var item in open.Where(i => i.Status == UpgradeQueueStatus.Waiting && i.NotAfter is { } end && now >= end))
        {
            Finish(item, UpgradeQueueStatus.Expired, L.T("Der Zeitraum war vorbei, bevor dieser Host an die Reihe kam.",
                "The time window was over before it was this host's turn."), now);
        }

        // 3) Nach einem Fehler hält der Stapel an: die übrigen Hosts werden gar nicht mehr begonnen. Das steht vor
        // dem Beginnen und zählt auch Fehler aus diesem Takt – sonst würde der nächste Host noch starten, während
        // der vorige gerade gescheitert ist.
        var failedBatches = (await db.ReleaseUpgradeQueue
                .Where(i => i.Status == UpgradeQueueStatus.Failed)
                .Select(i => i.BatchId)
                .Distinct()
                .ToListAsync(ct))
            .ToHashSet();
        failedBatches.UnionWith(open.Where(i => i.Status == UpgradeQueueStatus.Failed).Select(i => i.BatchId));
        foreach (var item in open.Where(i => i.Status == UpgradeQueueStatus.Waiting && failedBatches.Contains(i.BatchId)).ToList())
        {
            Finish(item, UpgradeQueueStatus.Cancelled, L.T("Nicht begonnen: Im selben Stapel ist ein Host gescheitert. Erst ansehen, dann neu einstellen.",
                "Not started: a host in the same batch failed. Look at it first, then queue again."), now);
        }

        // 4) Einen Host beginnen – nur einen, und nur wenn gerade keiner unterwegs ist. Notaus und der
        // Upgrade-Schalter halten nur das Beginnen auf: Was schon läuft, wird weiter verfolgt, sonst stünde ein
        // Eintrag für immer auf „Snapshot läuft“.
        var mayStart = features.IsOn(Feature.Automation) && features.IsOn(Feature.ReleaseUpgrades);
        if (mayStart && !open.Any(i => i.Status is UpgradeQueueStatus.Snapshotting or UpgradeQueueStatus.Running))
        {
            await StartNextAsync(db, features, open, preparation, now, ct);
        }

        await SaveAsync(db, notifier, ct);
    }

    /// <summary>
    /// Speichern und, wenn ein Stapel damit fertig ist, einmal benachrichtigen. Ein Job, den gleichzeitig jemand
    /// anderes für den Host angelegt hat, lässt das Speichern scheitern – dann versucht es der nächste Takt erneut.
    /// </summary>
    private static async Task SaveAsync(AppDbContext db, Notifier? notifier, CancellationToken ct)
    {
        var finishedBatches = db.ChangeTracker.Entries<ReleaseUpgradeQueueItem>()
            .Where(e => e.State == EntityState.Modified && e.Property(i => i.Status).IsModified)
            .Select(e => e.Entity.BatchId)
            .Distinct()
            .ToList();

        if (!await JobPlanner.TrySaveAsync(db, ct))
        {
            return;
        }

        if (notifier is null || finishedBatches.Count == 0)
        {
            return;
        }

        foreach (var batchId in finishedBatches)
        {
            var batch = await db.ReleaseUpgradeQueue.AsNoTracking().Where(i => i.BatchId == batchId).ToListAsync(ct);
            if (batch.Count == 0 || batch.Exists(i => i.IsOpen))
            {
                continue; // noch unterwegs
            }

            var done = batch.Count(i => i.Status == UpgradeQueueStatus.Succeeded);
            var failed = batch.Count(i => i.Status == UpgradeQueueStatus.Failed);
            notifier.Publish(failed > 0
                ? new Notification(NotificationEvents.RunNeedsAttention,
                    L.T($"Release-Upgrades angehalten: {failed} Host(s) gescheitert", $"Release upgrades stopped: {failed} host(s) failed"),
                    Summary(batch), NotificationSeverity.Critical, LinkPath: "/inventory?tab=os")
                : new Notification(NotificationEvents.RunFinished,
                    L.T($"Release-Upgrades fertig: {done} von {batch.Count} Host(s)", $"Release upgrades done: {done} of {batch.Count} host(s)"),
                    done == batch.Count ? "" : Summary(batch), NotificationSeverity.Success, LinkPath: "/inventory?tab=os"));
        }
    }

    private static string Summary(List<ReleaseUpgradeQueueItem> batch) =>
        string.Join(" · ", batch.Where(i => i.Status != UpgradeQueueStatus.Succeeded).Select(i => $"{i.HostName}: {i.Message}"));

    // --- Schritte je Host ---------------------------------------------------------------------------

    /// <summary>
    /// Der nächste wartende Host, dessen Zeitpunkt erreicht ist: noch einmal alles prüfen (es kann Stunden her sein,
    /// dass jemand ihn eingestellt hat), dann den Snapshot anstoßen. Der Eintrag wartet weiter, wenn gerade eine
    /// Patchpause gilt oder der Host noch einen anderen Job hat.
    /// </summary>
    private static async Task StartNextAsync(AppDbContext db, FeatureFlags features, List<ReleaseUpgradeQueueItem> open, IRunbookPreparation preparation, DateTime now, CancellationToken ct)
    {
        foreach (var item in open.Where(i => i.Status == UpgradeQueueStatus.Waiting && (i.StartAfter is null || now >= i.StartAfter)))
        {
            if (item.Host is not { } host || host.IsRevoked)
            {
                Finish(item, UpgradeQueueStatus.Skipped, L.T("Der Host ist gelöscht oder gesperrt.", "The host is deleted or revoked."), now);
                continue;
            }

            if (await PatchRules.ActiveFreezeAsync(db, host.SiteId, now, ct) is { } freeze)
            {
                // Pause gilt auch hier: Sie hält die ganze Reihe auf (die Reihenfolge bleibt), verwirft aber nichts.
                item.Message = PatchRules.FreezeNote(freeze);
                return;
            }

            if (await db.Jobs.AnyAsync(j => j.HostId == host.Id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct))
            {
                item.Message = JobPlanner.HostBusy;
                return; // Erst den anderen Job abwarten; die Reihe bleibt, wie sie ist.
            }

            var channel = ReleaseChannels.Normalize(item.Channel);
            var report = ReleaseServerModule.Parse(await db.ReleaseReadiness.AsNoTracking().FirstOrDefaultAsync(r => r.HostId == host.Id, ct), channel);

            // Dasselbe Tor wie der Knopf im Dashboard: Es gibt nur eine Stelle, die entscheidet, ob ein Host darf.
            var snapshots = features.IsOn(Feature.SnapshotTests);
            var action = OsInventoryEndpoints.UpgradeAction(host, report, feature: true, snapshots,
                OsInventoryEndpoints.QuickAction(host, snapshots), busy: false);
            if (!action.Available)
            {
                Finish(item, UpgradeQueueStatus.Skipped, OsInventoryEndpoints.UpgradeProblem(action.Reason!), now);
                continue;
            }

            if (!item.Target.Equals(report!.TargetName, StringComparison.OrdinalIgnoreCase))
            {
                Finish(item, UpgradeQueueStatus.Skipped, L.T($"Das Ziel hat sich geändert: eingestellt war {item.Target}, jetzt steht {report.TargetName} an.",
                    $"The target changed: {item.Target} was queued, now it would go to {report.TargetName}."), now);
                continue;
            }

            item.Method = report.Method;
            item.Snapshot = SnapshotNames.For(now);
            item.StartedAt = now;
            try
            {
                item.PendingTask = await preparation.StartSnapshotAsync(host, item.Snapshot,
                    $"AIOPatcher before release upgrade to {item.Target} ({host.Name})", ct);
            }
            catch (IntegrationException ex)
            {
                Finish(item, UpgradeQueueStatus.Failed, L.T($"Der Snapshot ist fehlgeschlagen: {ex.Message} Ohne Snapshot gibt es kein Release-Upgrade.",
                    $"The snapshot failed: {ex.Message} Without a snapshot there is no release upgrade."), now);
                return;
            }

            item.Status = UpgradeQueueStatus.Snapshotting;
            item.PrepareDeadline = now + SnapshotTimeout;
            item.Message = L.T($"Snapshot {item.Snapshot} läuft …", $"Snapshot {item.Snapshot} is running …");
            return;
        }
    }

    /// <summary>Snapshot fertig? Dann entsteht der Job – und erst dann. Sonst gibt es keinen Weg zurück.</summary>
    private static async Task PollSnapshotAsync(AppDbContext db, ReleaseUpgradeQueueItem item, IRunbookPreparation preparation, DateTime now, CancellationToken ct)
    {
        if (item.Host is not { } host || item.PendingTask is not { } task)
        {
            Finish(item, UpgradeQueueStatus.Failed, L.T("Der Host ist während des Snapshots verschwunden.", "The host disappeared while the snapshot was running."), now);
            return;
        }

        ProviderTaskStatus status;
        try
        {
            status = await preparation.GetTaskAsync(host, task, ct);
        }
        catch (IntegrationException ex)
        {
            Finish(item, UpgradeQueueStatus.Failed, L.T($"Der Stand des Snapshots ist nicht zu lesen: {ex.Message}",
                $"Cannot read the state of the snapshot: {ex.Message}"), now);
            return;
        }

        if (status.State == ProviderTaskState.Running)
        {
            if (now > item.PrepareDeadline)
            {
                Finish(item, UpgradeQueueStatus.Failed, L.T($"Der Snapshot ist nach {SnapshotTimeout.TotalMinutes:0} Minuten noch nicht fertig. Es wurde kein Upgrade angestoßen.",
                    $"The snapshot is not done after {SnapshotTimeout.TotalMinutes:0} minutes. No upgrade was started."), now);
            }

            return;
        }

        if (status.State != ProviderTaskState.Succeeded)
        {
            Finish(item, UpgradeQueueStatus.Failed, L.T($"Der Snapshot ist fehlgeschlagen: {status.Error} Ohne Snapshot gibt es kein Release-Upgrade.",
                $"The snapshot failed: {status.Error} Without a snapshot there is no release upgrade."), now);
            return;
        }

        var job = new PatchJob
        {
            HostId = host.Id,
            Type = JobType.ReleaseUpgrade,
            Scope = PatchScope.All,
            RequestedBy = item.RequestedBy,
            Payload = System.Text.Json.JsonSerializer.Serialize(new ReleaseUpgradeRequest(item.Target, item.Method, ReleaseChannels.Normalize(item.Channel)),
                PullJsonContext.Default.ReleaseUpgradeRequest),
            Summary = L.T($"Release-Upgrade auf {item.Target} (Snapshot {item.Snapshot})", $"Release upgrade to {item.Target} (snapshot {item.Snapshot})"),
        };
        db.Jobs.Add(job);
        db.AuditEntries.Add(new AuditEntry
        {
            Actor = item.RequestedBy, Action = "release.upgrade",
            Details = $"{host.Name}: → {item.Target} ({item.Method}), snapshot {item.Snapshot}, from the queue",
            SiteId = host.SiteId, HostId = host.Id,
        });
        item.JobId = job.Id;
        item.PendingTask = null;
        item.Status = UpgradeQueueStatus.Running;
        item.Message = L.T($"Snapshot {item.Snapshot} liegt, das Upgrade läuft.", $"Snapshot {item.Snapshot} is in place, the upgrade is running.");
    }

    /// <summary>Der Job ist das Ergebnis: Meldet der Agent ihn als erledigt, ist der Host durch.</summary>
    private static async Task PollJobAsync(AppDbContext db, ReleaseUpgradeQueueItem item, DateTime now, CancellationToken ct)
    {
        if (item.JobId is not { } jobId || await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId, ct) is not { } job)
        {
            Finish(item, UpgradeQueueStatus.Failed, L.T("Der Job ist nicht mehr vorhanden.", "The job no longer exists."), now);
            return;
        }

        switch (job.Status)
        {
            // „Mit Fehlern erledigt“ heißt beim Release-Upgrade: Der Host ist auf dem neuen Release, etwas blieb liegen.
            case JobStatus.Succeeded or JobStatus.SucceededWithErrors:
                Finish(item, UpgradeQueueStatus.Succeeded, job.Summary ?? L.T("Upgrade erledigt.", "Upgrade done."), now);
                break;
            case JobStatus.Failed or JobStatus.Rejected or JobStatus.Cancelled:
                Finish(item, UpgradeQueueStatus.Failed, job.Summary ?? $"Job {job.Status}.", now);
                break;
        }
    }

    private static void Finish(ReleaseUpgradeQueueItem item, UpgradeQueueStatus status, string message, DateTime now)
    {
        item.Status = status;
        item.Message = message;
        item.FinishedAt = now;
        item.PendingTask = null;
        item.PrepareDeadline = null;
    }
}
