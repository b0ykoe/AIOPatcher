using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Räumt periodisch auf:
/// - Geplante Jobs, die der Host nicht abholt (Einstellungen → Jobs: Frist), werden abgebrochen.
/// - Jobs, die seit Stunden "Running" sind und keine Logzeilen mehr liefern (Host weg), werden als fehlgeschlagen markiert.
/// - Logzeilen alter Jobs werden nach der Aufbewahrungsfrist gelöscht (der Job selbst bleibt für die Historie).
/// </summary>
public sealed class JobJanitor(IServiceScopeFactory scopes, AIOPatcherOptions options, ILogger<JobJanitor> logger, ScanSchedule? schedule = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan StaleAfter = TimeSpan.FromHours(6);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Job cleanup failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>
    /// Geplante Jobs abbrechen, die der Host in der eingestellten Frist nicht abgeholt hat (Host aus, Agent nicht erreichbar).
    /// Sonst stapeln sich für selten laufende Hosts Jobs, die beim nächsten Start alle nacheinander kämen. Jobs mit
    /// Wartungsfenster bleiben außen vor: um die kümmert sich <see cref="AutoPatchScheduler"/> am Fensterende.
    /// <para>
    /// Wer nur hinter einem anderen Job ansteht, verfällt nicht: Solange auf dem Host einer läuft, steht die Frist still,
    /// und danach beginnt sie von vorn.
    /// </para>
    /// </summary>
    /// <param name="expiry">Eingestellte Frist; null = Jobs verfallen nicht.</param>
    /// <returns>Anzahl der abgebrochenen Jobs.</returns>
    public static async Task<int> ExpireQueuedAsync(AppDbContext db, TimeSpan? expiry, DateTime now, CancellationToken ct)
    {
        if (expiry is not { } after)
        {
            return 0;
        }

        var queuedBefore = now - after;
        var expired = await db.Jobs
            .AsNoTracking()
            .Where(j => j.Status == JobStatus.Queued && j.NotAfter == null && j.CreatedAt < queuedBefore)
            .Where(j => !db.Jobs.Any(o => o.HostId == j.HostId && (o.Status == JobStatus.Running || o.StartedAt != null && o.FinishedAt >= queuedBefore)))
            .Select(j => new { j.Id, j.HostId, HostName = j.Host!.Name, j.Host.SiteId, j.Type })
            .ToListAsync(ct);
        var count = 0;
        foreach (var job in expired)
        {
            // Hat der Agent den Job im letzten Moment noch abgeholt, läuft er zu Ende (sonst ginge sein Ergebnis verloren).
            if (!await JobPlanner.TryWithdrawAsync(db, job.Id, ExpiredSummary(after), now, ct))
            {
                continue;
            }

            count++;
            db.AuditEntries.Add(new AuditEntry
            {
                Actor = "janitor", Action = "job.expired",
                Details = $"{job.HostName}: {job.Type} job was not picked up within {after.TotalHours:0} h.",
                SiteId = job.SiteId, HostId = job.HostId,
            });
        }

        await db.SaveChangesAsync(ct);
        return count;
    }

    private static string ExpiredSummary(TimeSpan after) => L.T(
        $"Abgelaufen: Der Host hat den Job in {after.TotalHours:0} Stunden nicht abgeholt. Bitte neu starten, wenn der Host wieder läuft.",
        $"Expired: the host did not pick up the job within {after.TotalHours:0} hours. Start it again once the host is up.");

    public async Task RunOnceAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = DateTime.UtcNow;
        var staleBefore = now - StaleAfter;
        var expired = await ExpireQueuedAsync(db, schedule?.JobExpiry, now, ct);

        var stale = await db.Jobs
            .Where(j => j.Status == JobStatus.Running && j.StartedAt < staleBefore)
            .Where(j => !j.LogEntries.Any(l => l.Timestamp > staleBefore))
            .ToListAsync(ct);
        foreach (var job in stale)
        {
            job.Status = JobStatus.Failed;
            job.FinishedAt = now;
            job.Summary = L.T($"Zeitüberschreitung: seit {StaleAfter.TotalHours:0} Stunden kein Lebenszeichen vom Agent.",
                $"Timed out: no sign of life from the agent for {StaleAfter.TotalHours:0} hours.");
        }

        await db.SaveChangesAsync(ct);

        var retentionBefore = now.AddDays(-options.JobLogRetentionDays);
        var deleted = await db.JobLogEntries
            .Where(l => l.Job!.FinishedAt != null && l.Job.FinishedAt < retentionBefore)
            .ExecuteDeleteAsync(ct);

        // Auslastung: 7 Tage Verlauf. Daten-Aufträge an Agents (ohne Job) nach 30 Tagen: Planung braucht nur die letzten Stunden.
        var samples = await db.MetricSamples.Where(s => s.At < now - MetricsHistory.Keep).ExecuteDeleteAsync(ct);
        var tasksBefore = now.AddDays(-30);
        var tasks = await db.AgentTasks
            .Where(t => t.JobId == null && t.CreatedAt < tasksBefore && t.Status != JobStatus.Running)
            .ExecuteDeleteAsync(ct);

        // Patchnotes: nach gut einem Jahr weg (Historie an Patch-Jobs reicht so weit), außer das Update steht noch an
        var changelogsBefore = now - UpdateChangelogs.Keep;
        await db.PackageChangelogs
            .Where(c => c.FetchedAt < changelogsBefore && !db.PendingUpdates.Any(u => u.Name == c.Name && u.AvailableVersion == c.Version))
            .ExecuteDeleteAsync(ct);

        // Paketlisten und Lücken von Images, die seit 30 Tagen kein Container mehr nutzt
        var imagesBefore = now - TimeSpan.FromDays(30);
        var unused = await db.ImagePackageSets
            .Where(s => s.CollectedAt < imagesBefore && !db.Containers.Any(c => c.ImageId == s.ImageId))
            .Select(s => s.ImageId)
            .ToListAsync(ct);
        if (unused.Count > 0)
        {
            await db.ImageVulnerabilities.Where(v => unused.Contains(v.ImageId)).ExecuteDeleteAsync(ct);
            await db.ImagePackageSets.Where(s => unused.Contains(s.ImageId)).ExecuteDeleteAsync(ct);
        }

        // Erledigte Einträge der Upgrade-Schlange: einen Monat Historie, die Jobs selbst bleiben länger.
        await db.ReleaseUpgradeQueue.Where(i => i.FinishedAt != null && i.FinishedAt < now.AddDays(-30)).ExecuteDeleteAsync(ct);

        // Protokoll der KI-Anfragen: 90 Tage (die Tagessummen bleiben)
        var aiBefore = now - Ai.UpdateSummaries.KeepRequests;
        await db.AiRequests.Where(r => r.At < aiBefore).ExecuteDeleteAsync(ct);

        // Pakete für Monitoring-Clients: nach 30 Tagen ohne Neuladen weg (werden bei Bedarf neu geholt)
        scope.ServiceProvider.GetService<Monitoring.MonitoringPackages>()?.CleanUp(now - TimeSpan.FromDays(30));
        // Update-Pakete braucht nach dem Job niemand mehr; eine Woche reicht für einen zweiten Versuch.
        scope.ServiceProvider.GetService<UpdatePackages>()?.CleanUp(now - TimeSpan.FromDays(7));

        if (stale.Count > 0 || expired > 0 || deleted > 0 || samples > 0 || tasks > 0)
        {
            logger.LogInformation("Cleaned up: {Stale} stale jobs, {Expired} expired jobs, {Lines} old log lines, {Samples} metric samples, {Tasks} agent tasks",
                stale.Count, expired, deleted, samples, tasks);
        }
    }
}
