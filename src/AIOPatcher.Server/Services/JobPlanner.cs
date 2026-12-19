using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Plant Jobs für einen oder viele Hosts nach denselben Regeln. Je Host gibt es eine Warteschlange: Es läuft immer nur ein
/// Job, weitere stellen sich hinten an und der Agent bekommt sie der Reihe nach. Wer nicht hineindarf, entscheidet
/// <see cref="Refusal"/>. Speichert nicht selbst: Der Aufrufer ergänzt das Audit und speichert mit <see cref="SaveAsync"/>.
/// </summary>
public static class JobPlanner
{
    public const int MaxHostsPerRequest = 500;

    public sealed record Skip(Guid HostId, string HostName, string Reason);

    public sealed record PlanResult(IReadOnlyList<PatchJob> Created, IReadOnlyList<Skip> Skipped);

    /// <summary>Grund für unbekannte Host-IDs (Aufrufer vergleichen darauf, gleiche Sprache innerhalb der Anfrage).</summary>
    public static string HostNotFound => L.T("Host existiert nicht.", "Host does not exist.");

    /// <summary>Nur für Jobs, die einen freien Host brauchen (Patch-Pläne, Release-Upgrades): Dort ist noch ein Job offen.</summary>
    public static string HostBusy => L.T("Es ist bereits ein Job geplant oder aktiv.", "A job is already queued or running.");

    /// <summary>Doppelklick, zwei Bediener oder schlicht vergessen: Genau das steht schon an.</summary>
    public static string AlreadyQueued => L.T("Genau dieser Job wartet oder läuft auf dem Host schon.", "This exact job is already waiting or running on the host.");

    /// <summary>Während eines Release-Upgrades (ab dem Snapshot davor) stellt sich nichts an.</summary>
    public static string UpgradeRunning => L.T("Auf dem Host läuft gerade ein Release-Upgrade. Bitte danach noch einmal versuchen.",
        "A release upgrade is in progress on this host. Please try again afterwards.");

    /// <summary>Name des eindeutigen Index: höchstens ein laufender Job je Host (siehe <see cref="TryClaimAsync"/>).</summary>
    public const string ActiveJobIndex = "IX_Jobs_HostId_Active";

    /// <summary>Von einem Patch-Plan oder dem Planer angelegt, nicht von einem Menschen.</summary>
    public static bool IsAutomated(string requestedBy) =>
        requestedBy == AutoPatchScheduler.Actor || requestedBy.StartsWith("runbook:", StringComparison.Ordinal);

    /// <summary>
    /// Warum sich dieser Job nicht anstellen darf; null = er darf.
    /// <list type="bullet">
    /// <item>Release-Upgrades und Patch-Pläne brauchen einen freien Host. Sie warten selbst und versuchen es wieder.</item>
    /// <item>Während eines Release-Upgrades kommt nichts dazu.</item>
    /// <item>Nichts doppelt, siehe <see cref="IsDuplicate"/>.</item>
    /// </list>
    /// </summary>
    /// <param name="open">Geplante und laufende Jobs dieses Hosts.</param>
    /// <param name="preparingUpgrade">Der Snapshot vor einem Release-Upgrade läuft (der Job dazu entsteht erst danach).</param>
    /// <param name="updatingStacks">Ein Patch-Plan rollt über Portainer gerade Stacks dieses Hosts aus (<see cref="StackUpdateJob"/>).</param>
    public static string? Refusal(PatchJob job, IReadOnlyCollection<PatchJob> open, bool preparingUpgrade, bool updatingStacks = false)
    {
        if (job.Type == JobType.ReleaseUpgrade)
        {
            return open.Count > 0 || updatingStacks ? HostBusy : null;
        }

        if (preparingUpgrade || open.Any(j => j.Type == JobType.ReleaseUpgrade))
        {
            return UpgradeRunning;
        }

        if (IsAutomated(job.RequestedBy))
        {
            return open.Count > 0 || updatingStacks ? HostBusy : null;
        }

        return IsDuplicate(job, open) ? AlreadyQueued : null;
    }

    /// <summary>
    /// Steht genau das schon an? Verglichen wird mit dem letzten offenen Job derselben Art: So bleibt „stoppen, starten,
    /// stoppen“ möglich, ein Doppelklick auf „Neu starten“ aber ein Neustart. Bei Container- und Programm-Updates zählt die
    /// Reihenfolge nicht; dort reicht es, wenn alles Gewünschte schon in einem offenen Job steckt. Jobs aus Patch-Plänen
    /// zählen nicht: Sie können durch den Notaus liegen bleiben und dürfen einen Bediener dann nicht aufhalten.
    /// </summary>
    private static bool IsDuplicate(PatchJob job, IReadOnlyCollection<PatchJob> open)
    {
        var sameType = open.Where(j => j.Type == job.Type && !IsAutomated(j.RequestedBy)).OrderBy(j => j.CreatedAt).ToList();
        if (sameType.Count == 0)
        {
            return false;
        }

        if (job.Type is JobType.ContainerUpdate or JobType.AppUpdate)
        {
            if (sameType.Any(j => SameWork(j, job)))
            {
                return true;
            }

            var underway = sameType.Where(j => j.Payload is null).SelectMany(Names).ToHashSet(StringComparer.Ordinal);
            return job.Payload is null && Names(job) is { Count: > 0 } wanted && wanted.All(underway.Contains);
        }

        // Ein neues Passwort kann ein anderes sein; vergleichen lässt es sich nicht (verschlüsselt, beim Agent schon gelöscht).
        return SameWork(sameType[^1], job) && !ComplianceEndpoints.SetsPassword(job);
    }

    private static List<string> Names(PatchJob job) => [.. (job.Packages ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)];

    private static bool SameWork(PatchJob a, PatchJob b) =>
        a.Scope == b.Scope && a.AllowReboot == b.AllowReboot && a.RemoveOldKernels == b.RemoveOldKernels
        && a.Packages == b.Packages && a.Payload == b.Payload && a.FirewallVersionId == b.FirewallVersionId;

    /// <summary>Darf sich dieser Job jetzt anstellen? Für Sammelaktionen, die Hosts mit Grund überspringen; null = ja.</summary>
    public static async Task<string?> RefusalAsync(AppDbContext db, PatchJob job, CancellationToken ct) =>
        (await QueuesAsync(db, [job.HostId], ct)).Refusal(job);

    /// <summary>Läuft auf dem Host ein Release-Upgrade oder der Snapshot davor? Vorab prüfen, wenn das Anlegen teuer ist (Upload).</summary>
    public static async Task<bool> UpgradeInProgressAsync(AppDbContext db, Guid hostId, CancellationToken ct) =>
        await db.Jobs.AnyAsync(j => j.HostId == hostId && j.Type == JobType.ReleaseUpgrade && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct)
        || await db.ReleaseUpgradeQueue.AnyAsync(i => i.HostId == hostId && i.Status == UpgradeQueueStatus.Snapshotting, ct);

    private sealed record Queues(ILookup<Guid, PatchJob> Open, HashSet<Guid> PreparingUpgrade, HashSet<Guid> UpdatingStacks)
    {
        public string? Refusal(PatchJob job) =>
            JobPlanner.Refusal(job, Open[job.HostId].ToList(), PreparingUpgrade.Contains(job.HostId), UpdatingStacks.Contains(job.HostId));

        public bool Busy(Guid hostId) => Open[hostId].Any() || PreparingUpgrade.Contains(hostId) || UpdatingStacks.Contains(hostId);
    }

    /// <summary>Hosts, auf denen ein Patch-Plan über Portainer Stacks ausrollt. Von Hand gestartete zählen nicht, sie halten nichts auf.</summary>
    public static IQueryable<Guid> UpdatingStacks(AppDbContext db) =>
        db.StackUpdateJobs.Where(j => (j.Status == JobStatus.Queued || j.Status == JobStatus.Running) && j.RunItem!.HostId != null).Select(j => j.RunItem!.HostId!.Value);

    /// <summary>Im selben Durchlauf schon für den Host angelegt (zwei Patch-Pläne im selben Takt), aber noch nicht gespeichert.</summary>
    private static HashSet<Guid> Unsaved(AppDbContext db) =>
        db.Jobs.Local.Where(j => db.Entry(j).State == EntityState.Added).Select(j => j.HostId)
            .Concat(db.StackUpdateJobs.Local.Where(j => db.Entry(j).State == EntityState.Added).Select(j => j.RunItem?.HostId).OfType<Guid>())
            .ToHashSet();

    /// <summary>Diese Hosts sind gerade beschäftigt; für Patch-Pläne, die dort etwas ohne den Agent tun (Portainer-Stacks).</summary>
    public static async Task<HashSet<Guid>> BusyAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct)
    {
        var queues = await QueuesAsync(db, hostIds, ct);
        var unsaved = Unsaved(db);
        return hostIds.Where(id => unsaved.Contains(id) || queues.Busy(id)).ToHashSet();
    }

    private static async Task<Queues> QueuesAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct)
    {
        var ids = hostIds.Distinct().ToList();
        var open = await db.Jobs.AsNoTracking()
            .Where(j => ids.Contains(j.HostId) && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
            .ToListAsync(ct);
        var preparing = await db.ReleaseUpgradeQueue
            .Where(i => i.Status == UpgradeQueueStatus.Snapshotting && i.HostId != null)
            .Select(i => i.HostId!.Value)
            .ToListAsync(ct);
        return new Queues(open.ToLookup(j => j.HostId), preparing.ToHashSet(), (await UpdatingStacks(db).ToListAsync(ct)).ToHashSet());
    }

    /// <summary>
    /// Speichert neu angelegte Jobs und stellt sie damit an. Prüfen und Speichern laufen in einer Transaktion, und SQLite
    /// lässt immer nur eine schreiben: Zwei Anfragen zur gleichen Zeit (Doppelklick, zwei Bediener, Plan und Bediener)
    /// sehen einander also immer und ergeben nicht zwei gleiche Jobs, etwa zwei Neustarts hintereinander.
    /// </summary>
    /// <returns>null = gespeichert; sonst der Grund der Ablehnung, dann ist nichts gespeichert.</returns>
    public static async Task<string?> SaveAsync(AppDbContext db, CancellationToken ct)
    {
        var added = db.ChangeTracker.Entries<PatchJob>().Where(e => e.State == EntityState.Added).Select(e => e.Entity)
            .Where(j => j.Status is JobStatus.Queued or JobStatus.Running).ToList();
        if (added.Count == 0)
        {
            await db.SaveChangesAsync(ct);
            return null;
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var queues = await QueuesAsync(db, added.Select(j => j.HostId).ToList(), ct);
        if (added.Select(queues.Refusal).FirstOrDefault(r => r is not null) is { } refused)
        {
            // Nichts davon später doch noch speichern (Audit-Einträge der abgelehnten Anfrage eingeschlossen)
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }

            return refused;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return null;
    }

    /// <summary>Wie <see cref="SaveAsync"/>, für Aufrufer, die es beim nächsten Takt einfach wieder versuchen.</summary>
    public static async Task<bool> TrySaveAsync(AppDbContext db, CancellationToken ct) => await SaveAsync(db, ct) is null;

    /// <summary>Verletzung des Index <see cref="ActiveJobIndex"/> (SQLite meldet die Spalte: "UNIQUE constraint failed: Jobs.HostId").</summary>
    private static bool IsActiveJobConflict(Exception ex) =>
        (ex as Microsoft.Data.Sqlite.SqliteException ?? ex.InnerException as Microsoft.Data.Sqlite.SqliteException) is { SqliteErrorCode: 19 } sqlite
        && sqlite.Message.Contains("Jobs.HostId", StringComparison.Ordinal);

    /// <summary>
    /// Geplanten Job zurückziehen (Abbrechen, Fenster verpasst, Plan abgebrochen), aber nur, solange er noch geplant ist:
    /// geprüft und gesetzt in einer Anweisung. Hat der Agent ihn inzwischen abgeholt, bleibt er unverändert und läuft zu
    /// Ende. Sonst stünde er als abgebrochen da, während der Agent patcht, und dessen Ergebnis würde abgewiesen.
    /// </summary>
    /// <param name="summary">Neuer Text am Job; null = bisherigen behalten.</param>
    /// <returns>true = zurückgezogen.</returns>
    public static async Task<bool> TryWithdrawAsync(AppDbContext db, Guid jobId, string? summary, DateTime now, CancellationToken ct)
    {
        var withdrawn = await db.Jobs
            .Where(j => j.Id == jobId && j.Status == JobStatus.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Cancelled)
                .SetProperty(j => j.FinishedAt, now)
                .SetProperty(j => j.Summary, j => summary ?? j.Summary)
                .SetProperty(j => j.ProtectedSecret, (string?)null), ct) == 1; // Passwort nie liegen lassen
        if (withdrawn)
        {
            await ReloadIfTrackedAsync(db, jobId, ct);
        }

        return withdrawn;
    }

    /// <summary>
    /// Geplanten Job für den Agent beanspruchen (Queued → Running), ebenfalls in einer Anweisung: Ein gleichzeitig
    /// abgebrochener Job wird nicht doch noch vergeben. false = nicht mehr geplant, oder auf dem Host läuft schon einer
    /// (<see cref="ActiveJobIndex"/>, zwei Abfragen zur gleichen Zeit). Der Stand des Jobs ist dann neu geladen.
    /// </summary>
    public static async Task<bool> TryClaimAsync(AppDbContext db, PatchJob job, DateTime now, CancellationToken ct)
    {
        bool claimed;
        try
        {
            claimed = await db.Jobs
                .Where(j => j.Id == job.Id && j.Status == JobStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(j => j.Status, JobStatus.Running)
                    .SetProperty(j => j.StartedAt, now), ct) == 1;
        }
        catch (Exception ex) when (IsActiveJobConflict(ex))
        {
            claimed = false;
        }

        await db.Entry(job).ReloadAsync(ct);
        return claimed;
    }

    private static async Task ReloadIfTrackedAsync(AppDbContext db, Guid jobId, CancellationToken ct)
    {
        if (db.ChangeTracker.Entries<PatchJob>().FirstOrDefault(e => e.Entity.Id == jobId) is { } entry)
        {
            await entry.ReloadAsync(ct);
        }
    }

    /// <summary>Je Host ein Job; Hosts, bei denen er sich nicht anstellen darf, stehen mit Grund unter Skipped.</summary>
    /// <param name="removeOldKernels">Nur für Patch-Jobs: nach den Updates alte Kernel entfernen (Scan und Neustart ändern keine Pakete).</param>
    public static async Task<PlanResult> PlanAsync(
        AppDbContext db,
        IReadOnlyCollection<Guid> hostIds,
        JobType type,
        PatchScope scope,
        bool allowReboot,
        string requestedBy,
        CancellationToken ct,
        bool removeOldKernels = false)
    {
        var wanted = hostIds.ToHashSet();

        // Homelab-Größenordnung: Hosts und offene Jobs passen bequem in den Speicher.
        var hosts = (await db.Hosts.ToListAsync(ct)).Where(h => wanted.Contains(h.Id)).ToList();
        var queues = await QueuesAsync(db, wanted, ct);
        var pending = Unsaved(db);

        var created = new List<PatchJob>();
        var skipped = new List<Skip>();

        foreach (var id in wanted.Where(id => hosts.All(h => h.Id != id)))
        {
            skipped.Add(new Skip(id, id.ToString(), HostNotFound));
        }

        foreach (var host in hosts.OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (host.IsRevoked)
            {
                skipped.Add(new Skip(host.Id, host.Name, L.T("Host ist gesperrt.", "Host is revoked.")));
                continue;
            }

            var job = new PatchJob
            {
                HostId = host.Id,
                Host = host,
                Type = type,
                Scope = scope,
                AllowReboot = type == JobType.Reboot || allowReboot,
                RemoveOldKernels = type == JobType.Patch && removeOldKernels,
                RequestedBy = requestedBy,
            };
            if ((pending.Contains(host.Id) ? HostBusy : queues.Refusal(job)) is { } refused)
            {
                skipped.Add(new Skip(host.Id, host.Name, refused));
                continue;
            }

            db.Jobs.Add(job);
            created.Add(job);
        }

        return new PlanResult(created, skipped);
    }
}
