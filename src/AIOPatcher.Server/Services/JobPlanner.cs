using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Plant Jobs für einen oder viele Hosts nach denselben Regeln: kein Job für gesperrte Hosts,
/// höchstens ein geplanter/aktiver Job pro Host. Speichert nicht selbst (Aufrufer ergänzt Audit und speichert mit
/// <see cref="TrySaveAsync"/>).
/// </summary>
public static class JobPlanner
{
    public const int MaxHostsPerRequest = 500;

    public sealed record Skip(Guid HostId, string HostName, string Reason);

    public sealed record PlanResult(IReadOnlyList<PatchJob> Created, IReadOnlyList<Skip> Skipped);

    /// <summary>Grund für unbekannte Host-IDs (Aufrufer vergleichen darauf, gleiche Sprache innerhalb der Anfrage).</summary>
    public static string HostNotFound => L.T("Host existiert nicht.", "Host does not exist.");

    /// <summary>Für den Host ist schon ein Job geplant oder aktiv (Text für Übersprungene und 409-Antworten).</summary>
    public static string HostBusy => L.T("Es ist bereits ein Job geplant oder aktiv.", "A job is already queued or running.");

    /// <summary>Name des eindeutigen Index: höchstens ein geplanter oder laufender Job je Host (siehe <see cref="TrySaveAsync"/>).</summary>
    public const string ActiveJobIndex = "IX_Jobs_HostId_Active";

    /// <summary>
    /// Speichert neu angelegte Jobs. Die Datenbank erlaubt je Host nur einen geplanten oder laufenden Job: Zwei Anfragen,
    /// die gleichzeitig prüfen und anlegen (Doppelklick, zwei Bediener, Patch-Plan und Bediener), ergäben sonst zwei Jobs,
    /// etwa zwei Neustarts hintereinander. false = eine andere Anfrage war schneller, dann ist nichts gespeichert.
    /// </summary>
    public static async Task<bool> TrySaveAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (IsActiveJobConflict(ex))
        {
            // Nichts davon später doch noch speichern (Audit-Einträge der abgelehnten Anfrage eingeschlossen)
            foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }

            return false;
        }
    }

    /// <summary>Verletzung des Index <see cref="ActiveJobIndex"/> (SQLite meldet die Spalte: "UNIQUE constraint failed: Jobs.HostId").</summary>
    public static bool IsActiveJobConflict(DbUpdateException ex) =>
        ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 } sqlite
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
    /// abgebrochener Job wird nicht doch noch vergeben. false = nicht mehr geplant (Stand des Jobs ist dann neu geladen).
    /// </summary>
    public static async Task<bool> TryClaimAsync(AppDbContext db, PatchJob job, DateTime now, CancellationToken ct)
    {
        var claimed = await db.Jobs
            .Where(j => j.Id == job.Id && j.Status == JobStatus.Queued)
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Running)
                .SetProperty(j => j.StartedAt, now), ct) == 1;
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

        // Homelab-Größenordnung: Hosts und aktive Jobs passen bequem in den Speicher.
        var hosts = (await db.Hosts.ToListAsync(ct)).Where(h => wanted.Contains(h.Id)).ToList();
        var busy = (await db.Jobs
                .Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running)
                .Select(j => j.HostId)
                .ToListAsync(ct))
            .ToHashSet();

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

            if (busy.Contains(host.Id))
            {
                skipped.Add(new Skip(host.Id, host.Name, HostBusy));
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
            db.Jobs.Add(job);
            created.Add(job);
        }

        return new PlanResult(created, skipped);
    }
}
