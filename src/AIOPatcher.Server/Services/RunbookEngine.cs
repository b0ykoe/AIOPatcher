using System.Text.Json;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Führt Abläufe aus: Welle für Welle Patch-Jobs anlegen, Ergebnis prüfen (Job erfolgreich, Host meldet sich
/// danach wieder, Neustart erledigt), bei Fehlern je nach Strategie anhalten. Startet geplante Abläufe im Fenster.
/// Die Logik ist statisch und bekommt die Zeit übergeben, damit sie testbar ist.
/// </summary>
public sealed class RunbookEngine(IServiceScopeFactory scopes, ServerClock clock, Notifier notifier, ILogger<RunbookEngine> logger, FeatureFlags features,
    AIOPatcherOptions options, PortainerStackUpdates stackUpdates) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>So oft werden die Auslöser reaktiver Pläne geprüft.</summary>
    private static readonly TimeSpan TriggerInterval = TimeSpan.FromMinutes(1);

    /// <summary>So lange darf ein Host nach erfolgreichem Patch-Job brauchen, um sich zurückzumelden.</summary>
    public static readonly TimeSpan VerifyTimeout = TimeSpan.FromMinutes(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        var triggersCheckedAt = DateTime.MinValue;
        do
        {
            if (!features.IsOn(Feature.Automation))
            {
                continue; // Notaus: Abläufe stehen, bis wieder eingeschaltet wird
            }

            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var now = DateTime.UtcNow;
                var checkTriggers = now - triggersCheckedAt >= TriggerInterval;
                if (checkTriggers)
                {
                    triggersCheckedAt = now;
                }

                await TickAsync(db, clock.Zone, now, stoppingToken, notifier,
                    scope.ServiceProvider.GetRequiredService<IRunbookPreparation>(), checkTriggers ? new TriggerCheck(options.OfflineAfter, features) : null);
                foreach (var id in await db.StackUpdateJobs.Where(j => j.RunItemId != null && j.Status == JobStatus.Queued).OrderBy(j => j.CreatedAt).ThenBy(j => j.StackName)
                             .Select(j => j.Id).ToListAsync(stoppingToken))
                {
                    stackUpdates.Enqueue(id);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Runbook engine failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>So lange darf ein Snapshot dauern (Hetzner-Snapshots großer Server brauchen etwas).</summary>
    public static readonly TimeSpan PrepareTimeout = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Läufe ändert immer nur einer: der Takt der Engine oder eine Aktion aus dem Dashboard (Starten, Fortsetzen, Freigeben,
    /// Abbrechen). Sonst legt ein Takt, der den Lauf noch als aktiv gelesen hat, nach dem Abbrechen weitere Patch-Jobs an
    /// (und überschreibt die übersprungenen Hosts), oder ein geplanter und ein manueller Start ergeben zwei Läufe desselben
    /// Plans. Ein Server-Prozess je Datenbank, daher reicht eine Sperre im Prozess.
    /// </summary>
    private static readonly SemaphoreSlim RunLock = new(1, 1);

    /// <summary>Führt eine Änderung an Läufen unter der Sperre aus (siehe <see cref="RunLock"/>); Daten erst darin laden.</summary>
    public static async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await RunLock.WaitAsync(ct);
        try
        {
            return await action();
        }
        finally
        {
            RunLock.Release();
        }
    }

    /// <param name="triggers">Auslöser reaktiver Pläne mitprüfen; null = in diesem Takt nicht.</param>
    public static Task TickAsync(AppDbContext db, TimeZoneInfo zone, DateTime now, CancellationToken ct, Notifier? notifier = null, IRunbookPreparation? preparation = null,
        TriggerCheck? triggers = null) =>
        ExclusiveAsync(async () =>
        {
            await TickCoreAsync(db, zone, now, ct, notifier, preparation, triggers);
            return true;
        }, ct);

    private static async Task TickCoreAsync(AppDbContext db, TimeZoneInfo zone, DateTime now, CancellationToken ct, Notifier? notifier, IRunbookPreparation? preparation,
        TriggerCheck? triggers)
    {
        var before = await db.RunbookRuns
            .Where(r => r.Status == RunStatus.Running || r.Status == RunStatus.WaitingApproval || r.Status == RunStatus.Paused)
            .Select(r => new { r.Id, r.Status })
            .ToDictionaryAsync(r => r.Id, r => r.Status, ct);

        await ScheduleAsync(db, zone, now, ct);
        if (triggers is not null)
        {
            await ReactivePlans.EvaluateAsync(db, triggers, zone, now, ct);
        }

        var runs = await db.RunbookRuns
            .Include(r => r.Runbook)
            .Include(r => r.Waves)
            .Include(r => r.Items)
            .Where(r => r.Status == RunStatus.Running)
            .ToListAsync(ct);

        foreach (var run in runs)
        {
            await AdvanceAsync(db, run, now, ct, preparation);
        }

        // Nur Läufe, die in diesem Durchlauf entstanden sind oder ihren Status gewechselt haben.
        db.ChangeTracker.DetectChanges();
        var changedRuns = db.ChangeTracker.Entries<RunbookRun>()
            .Where(e => e.State == EntityState.Added || (e.Property(r => r.Status).IsModified && (!before.TryGetValue(e.Entity.Id, out var old) || old != e.Entity.Status)))
            .Select(e => e.Entity)
            .ToList();
        var triggered = changedRuns.Where(r => r.RequestedBy == ReactivePlans.Actor && !before.ContainsKey(r.Id) && db.Entry(r).State == EntityState.Added).ToList();

        if (!await JobPlanner.TrySaveAsync(db, ct))
        {
            return; // Ein Host bekam gleichzeitig einen anderen Job: der nächste Takt plant neu und wartet auf ihn
        }

        if (notifier is not null)
        {
            foreach (var run in triggered)
            {
                notifier.Publish(new Notification(NotificationEvents.RunTriggered,
                    L.T($"Patch-Plan „{run.Runbook!.Name}“ hat ausgelöst", $"Patch plan \"{run.Runbook!.Name}\" was triggered"),
                    run.TriggerReason ?? "", NotificationSeverity.Warning, LinkPath: $"/runs/{run.Id}"));
            }

            foreach (var run in changedRuns)
            {
                if (NotificationFor(run) is { } notification)
                {
                    notifier.Publish(notification);
                }
            }
        }
    }

    private static Notification? NotificationFor(RunbookRun run)
    {
        var name = run.Runbook?.Name ?? "?";
        var link = $"/runs/{run.Id}";
        return run.Status switch
        {
            RunStatus.Paused => new Notification(NotificationEvents.RunNeedsAttention,
                L.T($"Patch-Plan „{name}“ angehalten", $"Patch plan \"{name}\" paused"), run.Message ?? "", NotificationSeverity.Warning, LinkPath: link),
            RunStatus.WaitingApproval => new Notification(NotificationEvents.RunNeedsAttention,
                L.T($"Patch-Plan „{name}“ wartet auf Freigabe", $"Patch plan \"{name}\" waiting for approval"), run.Message ?? "", NotificationSeverity.Info, LinkPath: link),
            RunStatus.Succeeded => new Notification(NotificationEvents.RunFinished,
                L.T($"Patch-Plan „{name}“ abgeschlossen", $"Patch plan \"{name}\" finished"), run.Message ?? "", NotificationSeverity.Success, LinkPath: link),
            RunStatus.Failed => new Notification(NotificationEvents.RunFinished,
                L.T($"Patch-Plan „{name}“ mit Fehlern beendet", $"Patch plan \"{name}\" finished with errors"), run.Message ?? "", NotificationSeverity.Critical, LinkPath: link),
            _ => null,
        };
    }

    // --- Start ------------------------------------------------------------------------------------

    public static bool IsActive(RunStatus status) => status is RunStatus.Running or RunStatus.WaitingApproval or RunStatus.Paused;

    /// <summary>Eingrenzung eines reaktiven Laufs.</summary>
    /// <param name="Hosts">Betroffene Hosts; bei Container-Plänen mit den betroffenen Containern (kommagetrennt).</param>
    /// <param name="Reason">Was ausgelöst hat, für Lauf-Seite und Benachrichtigung.</param>
    public sealed record RunScope(IReadOnlyDictionary<Guid, string?> Hosts, string Reason);

    /// <summary>Friert Wellen und Hosts ein und legt den Lauf an. Speichert nicht selbst.</summary>
    /// <param name="only">Nur diese Hosts des Plans (Gruppen ohne betroffenen Host entfallen); null = alle.</param>
    public static async Task<RunbookRun> StartRunAsync(AppDbContext db, Guid runbookId, string requestedBy, DateTime now, DateTime? notAfter, CancellationToken ct,
        RunScope? only = null)
    {
        var runbook = await db.Runbooks
                          .Include(r => r.Waves)
                          .SingleOrDefaultAsync(r => r.Id == runbookId, ct)
                      ?? throw new InvalidOperationException(L.T("Patch-Plan existiert nicht.", "Patch plan does not exist."));

        if (await db.RunbookRuns.AnyAsync(r => r.RunbookId == runbookId && (r.Status == RunStatus.Running || r.Status == RunStatus.WaitingApproval || r.Status == RunStatus.Paused), ct))
        {
            throw new InvalidOperationException(L.T("Für diesen Patch-Plan ist bereits ein Lauf aktiv.", "This patch plan already has an active run."));
        }

        // Mitglieder beim Start einfrieren: ausgewählte Hosts, Tag-/Site-Regeln, "alle übrigen"
        var membership = await PatchPlans.MembersAsync(db, runbook, ct);
        var memberIds = membership.Where(m => only is null || only.Hosts.ContainsKey(m.Key)).ToLookup(m => m.Value.GroupId, m => m.Key);
        var allIds = memberIds.SelectMany(g => g).ToList();
        var names = await db.Hosts.Where(h => allIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.Name, ct);
        var waves = runbook.Waves.Where(w => memberIds[w.Id].Any()).OrderBy(w => w.Order).ToList();
        if (waves.Count == 0)
        {
            throw new InvalidOperationException(L.T("Der Patch-Plan enthält keine Hosts.", "The patch plan contains no hosts."));
        }

        var run = new RunbookRun
        {
            RunbookId = runbook.Id,
            Runbook = runbook,
            RequestedBy = requestedBy,
            CreatedAt = now,
            NotAfter = notAfter,
            FailurePolicy = runbook.FailurePolicy,
            CurrentWave = waves[0].Order,
            Target = runbook.Target,
            TriggerReason = only?.Reason,
        };

        foreach (var wave in waves)
        {
            run.Waves.Add(new RunbookRunWave
            {
                Order = wave.Order,
                Name = wave.Name,
                Scope = wave.Scope,
                AllowReboot = wave.AllowReboot,
                RemoveOldKernels = wave.RemoveOldKernels,
                RequireApproval = wave.RequireApproval,
                SnapshotBeforePatch = wave.SnapshotBeforePatch,
                RequireBackupWithinHours = wave.RequireBackupWithinHours,
                PauseAfterMinutes = wave.PauseAfterMinutes,
                ContainerInclude = wave.ContainerInclude,
                ContainerExclude = wave.ContainerExclude,
                RunAppScripts = wave.RunAppScripts,
                IncludePortainerStacks = wave.IncludePortainerStacks,
            });
            foreach (var hostId in memberIds[wave.Id].OrderBy(id => names.GetValueOrDefault(id), StringComparer.OrdinalIgnoreCase))
            {
                run.Items.Add(new RunbookRunItem
                {
                    WaveOrder = wave.Order, HostId = hostId, HostName = names.GetValueOrDefault(hostId) ?? "?", Containers = only?.Hosts[hostId],
                });
            }
        }

        if (waves[0].RequireApproval)
        {
            run.Status = RunStatus.WaitingApproval;
            run.Message = WaitingForApproval(waves[0].Name);
        }

        db.RunbookRuns.Add(run);
        return run;
    }

    // --- Fortschritt --------------------------------------------------------------------------------

    public static async Task AdvanceAsync(AppDbContext db, RunbookRun run, DateTime now, CancellationToken ct, IRunbookPreparation? preparation = null)
    {
        if (run.ResumeAt is { } resume)
        {
            if (now < resume)
            {
                return; // Pause nach der vorigen Gruppe
            }

            run.ResumeAt = null;
            run.Message = null;
        }

        var wave = run.Waves.Single(w => w.Order == run.CurrentWave);
        var items = run.Items.Where(i => i.WaveOrder == run.CurrentWave).ToList();

        var jobIds = items.Where(i => i.JobId != null).Select(i => i.JobId!.Value).ToList();
        var jobs = await db.Jobs.Where(j => jobIds.Contains(j.Id)).ToDictionaryAsync(j => j.Id, ct);
        var hostIds = items.Where(i => i.HostId != null).Select(i => i.HostId!.Value).ToList();
        var hosts = await db.Hosts.Include(h => h.Integration).Where(h => hostIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, ct);
        var stackJobs = run.Target == PlanTarget.Containers ? await StackJobsAsync(db, items, ct) : NoStackJobs;

        // 1) Laufende Snapshots, Jobs und Prüfungen auswerten
        foreach (var item in items)
        {
            if (item.Status == RunItemStatus.Preparing)
            {
                await PollPreparationAsync(item, item.HostId is { } hid ? hosts.GetValueOrDefault(hid) : null, preparation, now, ct);
            }

            var stacks = stackJobs[item.Id].ToList();
            if (item.Status == RunItemStatus.Running && item.JobId is null && stacks.Count > 0)
            {
                // Erst die Stacks, dann der Agent: Sein Auftrag könnte Portainer selbst aktualisieren
                if (stacks.All(s => s.Status is not (JobStatus.Queued or JobStatus.Running)))
                {
                    if (item.HostId is { } hostId && await AgentWorkLeftAsync(db, wave, item, hostId, ct))
                    {
                        item.Status = RunItemStatus.Pending;
                        item.Message = StackResults(stacks);
                    }
                    else
                    {
                        EndStacks(item, stacks, now);
                    }
                }
            }
            else if (item.Status == RunItemStatus.Running)
            {
                if (item.JobId is not { } jobId || !jobs.TryGetValue(jobId, out var job))
                {
                    Finish(item, RunItemStatus.Failed, L.T("Job nicht mehr vorhanden.", "Job no longer exists."), now);
                    continue;
                }

                switch (job.Status)
                {
                    // „Mit Fehlern erledigt" zählt als gepatcht: einzelne kaputte Updates halten den Plan nicht an.
                    case JobStatus.Succeeded or JobStatus.SucceededWithErrors:
                        item.Status = RunItemStatus.Verifying;
                        item.VerifyDeadline = now + VerifyTimeout;
                        item.Message = L.T("Prüfe, ob sich der Host zurückmeldet …", "Checking whether the host reports back …");
                        break;
                    case JobStatus.Failed or JobStatus.Rejected or JobStatus.Cancelled:
                        Finish(item, RunItemStatus.Failed, Sentences(job.Summary ?? $"Job {job.Status}.", StackResults(stacks), item.Note), now);
                        break;
                }
            }

            if (item.Status == RunItemStatus.Verifying)
            {
                Verify(item, item.HostId is { } id ? hosts.GetValueOrDefault(id) : null, item.JobId is { } jid ? jobs.GetValueOrDefault(jid) : null, stacks, wave, now);
            }
        }

        // Fehler halten den Lauf an, außer sie sind bestätigt (Fortsetzen) oder der Plan macht ohnehin weiter.
        var acknowledged = run.AcknowledgedWave == run.CurrentWave || run.FailurePolicy == RunbookFailurePolicy.ContinueAndReport;
        var hasFailures = items.Any(i => i.Status == RunItemStatus.Failed) && !acknowledged;
        var stopNow = hasFailures && run.FailurePolicy == RunbookFailurePolicy.StopImmediately;
        var windowClosed = run.NotAfter is { } end && now >= end;

        // 2) Offene Hosts dieser Welle starten
        if (!stopNow && !windowClosed)
        {
            await StartPendingAsync(db, run, wave, items, hosts, stackJobs, now, ct, preparation);
        }

        var inFlight = items.Any(i => i.Status is RunItemStatus.Preparing or RunItemStatus.Running or RunItemStatus.Verifying);
        if (inFlight)
        {
            return;
        }

        // 3) Welle abgeschlossen oder angehalten?
        if (stopNow)
        {
            Pause(run, L.T($"Gruppe „{wave.Name}“: Fehler, weitere Hosts nicht gestartet. Fortsetzen oder abbrechen.",
                $"Group \"{wave.Name}\": error, remaining hosts not started. Continue or cancel."));
            return;
        }

        if (items.Any(i => i.Status == RunItemStatus.Pending))
        {
            if (windowClosed)
            {
                if (EndsWithWindow(run))
                {
                    EndAtWindowClose(run, stackJobs, now);
                    return;
                }

                Pause(run, L.T("Wartungsfenster vorbei, offene Hosts nicht gestartet. Fortsetzen oder abbrechen.",
                    "Maintenance window over, pending hosts not started. Continue or cancel."));
            }

            return; // wartet (z. B. auf einen anderen Job des Hosts)
        }

        if (hasFailures)
        {
            var failed = items.Count(i => i.Status == RunItemStatus.Failed);
            Pause(run, L.T($"Gruppe „{wave.Name}“: {failed} Host(s) fehlgeschlagen. Fortsetzen (nächste Gruppe) oder abbrechen.",
                $"Group \"{wave.Name}\": {failed} host(s) failed. Continue (next group) or cancel."));
            return;
        }

        var next = run.Waves.Where(w => w.Order > run.CurrentWave).OrderBy(w => w.Order).FirstOrDefault();
        if (next is null)
        {
            Complete(run, now, 0);
            return;
        }

        run.CurrentWave = next.Order;
        if (wave.PauseAfterMinutes is int pause and > 0)
        {
            run.ResumeAt = now.AddMinutes(pause);
            run.Message = L.T($"Pause nach „{wave.Name}“ bis {run.ResumeAt:HH:mm} UTC.", $"Pause after \"{wave.Name}\" until {run.ResumeAt:HH:mm} UTC.");
        }

        if (next.RequireApproval && !next.Approved)
        {
            run.Status = RunStatus.WaitingApproval;
            run.Message = WaitingForApproval(next.Name);
        }
        else if (windowClosed && EndsWithWindow(run))
        {
            EndAtWindowClose(run, stackJobs, now);
        }
        else if (windowClosed)
        {
            Pause(run, L.T($"Wartungsfenster vorbei, Gruppe „{next.Name}“ nicht gestartet. Fortsetzen oder abbrechen.",
                $"Maintenance window over, group \"{next.Name}\" not started. Continue or cancel."));
        }
        else if (run.ResumeAt is null)
        {
            run.Message = null;
        }
    }

    /// <summary>
    /// Am Fensterende beenden statt anhalten? Reaktive Läufe immer: Wer nicht mehr drankam, gilt wieder als ausgelöst und kommt
    /// im nächsten Fenster dran; ein angehaltener Lauf würde genau das blockieren.
    /// </summary>
    private static bool EndsWithWindow(RunbookRun run) => run.FailurePolicy == RunbookFailurePolicy.ContinueAndReport || run.RequestedBy == ReactivePlans.Actor;

    private static async Task StartPendingAsync(AppDbContext db, RunbookRun run, RunbookRunWave wave, List<RunbookRunItem> items, Dictionary<Guid, ManagedHost> hosts,
        ILookup<long, StackUpdateJob> stackJobs, DateTime now, CancellationToken ct, IRunbookPreparation? preparation)
    {
        var pending = new List<RunbookRunItem>();
        foreach (var item in items.Where(i => i.Status == RunItemStatus.Pending))
        {
            var host = item.HostId is { } id ? hosts.GetValueOrDefault(id) : null;
            if (host is null)
            {
                Finish(item, RunItemStatus.Skipped, L.T("Host existiert nicht mehr.", "Host no longer exists."), now);
            }
            else if (host.IsRevoked)
            {
                Finish(item, RunItemStatus.Skipped, L.T("Host ist gesperrt.", "Host is revoked."), now);
            }
            else
            {
                pending.Add(item);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        // Pause gilt nur für automatische Läufe; manuell gestartete Läufe hat jemand bewusst angestoßen.
        if (RespectsFreezes(run))
        {
            var siteIds = pending.Select(i => hosts[i.HostId!.Value].SiteId).Distinct().ToList();
            if (await PatchRules.ActiveFreezeAsync(db, siteIds, now, ct) is { } freeze)
            {
                if (run.FailurePolicy == RunbookFailurePolicy.ContinueAndReport)
                {
                    // nicht anhalten (das blockierte die nächsten Fenster), nur nichts Neues starten; endet mit dem Fenster
                    run.Message = PatchRules.FreezeNote(freeze);
                    return;
                }

                Pause(run, PatchRules.FreezeNote(freeze) + L.T(" Fortsetzen oder abbrechen.", " Continue or cancel."));
                return;
            }
        }

        Dictionary<Guid, ContainerWork>? containers = null;
        if (run.Target == PlanTarget.Containers)
        {
            (pending, containers) = await SelectContainersAsync(db, wave, pending, hosts, stackJobs, now, ct);
            if (pending.Count == 0)
            {
                return;
            }
        }
        else if (ReactivePlans.IsAutomatic(run.RequestedBy))
        {
            var todo = new List<RunbookRunItem>();
            foreach (var item in pending)
            {
                if (item.SnapshotTakenAt is null && await PatchPlans.NothingToDoAsync(db, hosts[item.HostId!.Value], wave.Scope, wave.AllowReboot, now, ct))
                {
                    Finish(item, RunItemStatus.Skipped, L.T("Nichts zu tun: laut letztem Scan kein Update, das installiert werden darf.", "Nothing to do: no update to install according to the last scan."), now);
                }
                else
                {
                    todo.Add(item);
                }
            }

            pending = todo;
            if (pending.Count == 0)
            {
                return;
            }
        }

        // Erst die VMs, dann der Hypervisor (sein Neustart reißt sonst laufende VM-Updates mit)
        pending = await GuestsBeforeHypervisorsAsync(db, items, pending, hosts, ct);
        if (pending.Count == 0)
        {
            return;
        }

        // Vorbedingungen und Snapshot: Hosts, die noch vorbereitet werden, bekommen in diesem Durchlauf keinen Job.
        if (wave.SnapshotBeforePatch || wave.RequireBackupWithinHours is not null)
        {
            var ready = new List<RunbookRunItem>();
            foreach (var item in pending)
            {
                // Stacks schon ausgerollt: Backup und Snapshot waren davor dran
                if (stackJobs[item.Id].Any() || await PrepareAsync(item, hosts[item.HostId!.Value], wave, preparation, now, ct))
                {
                    ready.Add(item);
                }
            }

            pending = ready;
            if (pending.Count == 0)
            {
                return;
            }
        }

        if (containers is not null)
        {
            var withStacks = pending.Where(i => containers[i.HostId!.Value].Stacks.Count > 0).ToList();
            await StartStacksAsync(db, run, withStacks, containers, now, ct);
            pending = pending.Except(withStacks).ToList();
            if (pending.Count == 0)
            {
                return;
            }
        }

        var plan = await JobPlanner.PlanAsync(db, pending.Select(i => i.HostId!.Value).ToList(), containers is null ? JobType.Patch : JobType.ContainerUpdate,
            wave.Scope, wave.AllowReboot, $"runbook:{run.Runbook?.Name ?? "runbook"}", ct, wave.RemoveOldKernels);

        foreach (var item in pending)
        {
            var job = plan.Created.FirstOrDefault(j => j.HostId == item.HostId);
            if (job is null)
            {
                item.Message = L.T("Wartet: Für den Host läuft gerade ein anderer Job.", "Waiting: another job is currently running for this host.");
                continue;
            }

            containers?[job.HostId].Apply(job);

            job.CreatedAt = now;
            job.NotAfter = run.NotAfter; // geplanter Lauf: nur innerhalb des Fensters starten
            item.Status = RunItemStatus.Running;
            item.JobId = job.Id;
            item.StartedAt = now;
            item.Message = null;
        }
    }

    // --- Portainer-Stacks -----------------------------------------------------------------------------

    private static readonly ILookup<long, StackUpdateJob> NoStackJobs = Array.Empty<StackUpdateJob>().ToLookup(_ => 0L);

    private static async Task<ILookup<long, StackUpdateJob>> StackJobsAsync(AppDbContext db, IEnumerable<RunbookRunItem> items, CancellationToken ct)
    {
        var ids = items.Select(i => i.Id).ToList();
        return (await db.StackUpdateJobs.AsNoTracking().Where(j => j.RunItemId != null && ids.Contains(j.RunItemId.Value)).OrderBy(j => j.StackName).ToListAsync(ct))
            .ToLookup(j => j.RunItemId!.Value);
    }

    /// <summary>Stellt die Stacks eines Hosts bei <see cref="PortainerStackUpdates"/> an; alle auf einmal, sobald dort nichts anderes läuft.</summary>
    private static async Task StartStacksAsync(AppDbContext db, RunbookRun run, List<RunbookRunItem> items, Dictionary<Guid, ContainerWork> containers, DateTime now, CancellationToken ct)
    {
        if (items.Count == 0)
        {
            return;
        }

        var busy = await JobPlanner.BusyAsync(db, items.Select(i => i.HostId!.Value).ToList(), ct);
        var updating = (await db.StackUpdateJobs.Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running).Select(j => new { j.IntegrationId, j.StackId }).ToListAsync(ct))
            .Select(j => (j.IntegrationId, j.StackId)).ToHashSet();
        foreach (var item in items)
        {
            var stacks = containers[item.HostId!.Value].Stacks;
            if (busy.Contains(item.HostId.Value))
            {
                item.Message = L.T("Wartet: Für den Host läuft gerade ein anderer Job.", "Waiting: another job is currently running for this host.");
                continue;
            }

            if (stacks.FirstOrDefault(s => updating.Contains(s.Stack.Key)) is { } other)
            {
                item.Message = L.T($"Wartet: Stack {other.Stack.Name} wird gerade schon aktualisiert.", $"Waiting: stack {other.Stack.Name} is already being updated.");
                continue;
            }

            foreach (var stack in stacks)
            {
                db.StackUpdateJobs.Add(new StackUpdateJob
                {
                    IntegrationId = stack.Stack.IntegrationId,
                    StackId = stack.Stack.Stack.Id,
                    EnvironmentId = stack.Stack.Stack.EnvironmentId,
                    StackName = stack.Stack.Name,
                    RequestedBy = $"runbook:{run.Runbook?.Name ?? "runbook"}",
                    CreatedAt = now,
                    NotAfter = run.NotAfter,
                    RunItem = item,
                    KeepContainers = stack.Keep.Count == 0 ? null : string.Join(',', stack.Keep),
                });
            }

            var names = string.Join(", ", stacks.Select(s => s.Stack.Name));
            item.Status = RunItemStatus.Running;
            item.StartedAt = now;
            item.Message = L.T($"Portainer rollt neu aus: {names}", $"Portainer is redeploying: {names}");
        }
    }

    /// <summary>Alle Stacks sind durch, und für den Agent ist nichts mehr zu tun.</summary>
    private static void EndStacks(RunbookRunItem item, IReadOnlyList<StackUpdateJob> stacks, DateTime now)
    {
        if (stacks.Any(s => s.Status is JobStatus.Succeeded))
        {
            item.Status = RunItemStatus.Verifying;
            item.VerifyDeadline = now + VerifyTimeout;
            item.Message = L.T("Prüfe, ob sich der Host zurückmeldet …", "Checking whether the host reports back …");
        }
        else
        {
            Finish(item, StacksFailed(stacks) ? RunItemStatus.Failed : RunItemStatus.Skipped, Sentences(StackResults(stacks), item.Note), now);
        }
    }

    /// <summary>Rejected heißt "bewusst nicht ausgerollt" (siehe <see cref="PortainerStackUpdates"/>) und zählt nicht als Fehler.</summary>
    private static bool StacksFailed(IEnumerable<StackUpdateJob> stacks) => stacks.Any(s => s.Status is JobStatus.Failed or JobStatus.Cancelled);

    /// <summary>Was aus den Stacks des Hosts wurde; leer = es gab keine.</summary>
    private static string StackResults(IReadOnlyCollection<StackUpdateJob> stacks)
    {
        var updated = string.Join(", ", stacks.Where(s => s.Status == JobStatus.Succeeded).Select(s => s.StackName));
        return Sentences([
            updated.Length == 0 ? null : L.T($"Über Portainer neu ausgerollt: {updated}.", $"Redeployed through Portainer: {updated}."),
            .. stacks.Where(s => s.Status is JobStatus.Failed or JobStatus.Cancelled or JobStatus.Rejected).Select(s => $"Stack {s.StackName}: {(s.Summary ?? s.Status.ToString()).TrimEnd('.')}."),
        ]);
    }

    private static string Sentences(params string?[] parts) => string.Join(" ", parts.Where(p => !string.IsNullOrEmpty(p)));

    /// <summary>
    /// Hält dieser Lauf Patchpausen ein? Nach "Fortsetzen" nicht mehr, das war eine bewusste Entscheidung: Geplanten Läufen
    /// fehlt dann die Fenstergrenze, bei reaktiven (oft ganz ohne Fenster) zählt die bestätigte Gruppe.
    /// </summary>
    private static bool RespectsFreezes(RunbookRun run) => run.RequestedBy switch
    {
        AutoPatchScheduler.Actor => run.NotAfter != null,
        ReactivePlans.Actor => run.Runbook?.IgnoreFreezes != true && run.AcknowledgedWave != run.CurrentWave,
        _ => false,
    };

    /// <summary>Was auf einem Host zu tun ist: Stacks über Portainer, danach für den Agent einzelne Container und höchstens eine App über ihr Update-Skript.</summary>
    /// <param name="Blocked">Neues Image, bleibt aber liegen.</param>
    /// <param name="Apps">Passende Apps mit Update-Skript, auch ohne neue Version.</param>
    private sealed record ContainerWork(List<string> Names, ContainerPlans.App? App, IReadOnlyList<ContainerPlans.StackUpdate> Stacks, IReadOnlyList<ContainerPlans.Blocked> Blocked,
        IReadOnlyList<ContainerPlans.App> Apps)
    {
        public static ContainerWork Of(RunbookRunWave wave, RunbookRunItem item, IEnumerable<ContainerPlans.Candidate> candidates, IEnumerable<ContainerPlans.App> apps)
        {
            var wanted = item.Containers?.Split(',');
            var selection = ContainerPlans.Select(candidates, wave.ContainerInclude, wave.ContainerExclude, wave.IncludePortainerStacks, wanted);
            var matching = apps
                .Where(a => ContainerPlans.Matches(wave.ContainerInclude, wave.ContainerExclude, a) && (wanted is null || a.Containers.Any(c => wanted.Contains(c.Name))))
                .ToList();
            var app = matching.FirstOrDefault(a => a.Blocker is null); // mehrere auf einem Host: die nächste im nächsten Lauf
            return new ContainerWork(ContainerPlans.TakeForJob(selection.Agent.Select(c => c.Container.Name), reserve: app?.Container.Name), app,
                selection.Stacks, selection.Blocked, matching);
        }

        /// <summary>Was der Agent dafür können muss; leer = für ihn ist nichts zu tun.</summary>
        public List<string> AgentActions()
        {
            var actions = new List<string>();
            if (App is not null)
            {
                actions.Add(ModuleActions.Recipe);
            }

            if (Names.Count > 0)
            {
                actions.Add(Names.Count > 1 ? ModuleActions.AppUpdateMany : ModuleActions.AppUpdate);
            }

            return actions;
        }

        public void Apply(PatchJob job)
        {
            if (App is null)
            {
                job.Packages = string.Join(',', Names);
                job.Summary = Names.Count == 1 ? null : L.T($"{Names.Count} Container aktualisieren", $"Update {Names.Count} containers");
                return;
            }

            // Ein Job für beides: Der Agent aktualisiert erst die Container, dann startet er das Skript (nach eigener Prüfung)
            job.Packages = string.Join(',', [.. Names, App.Container.Name]);
            job.Payload = JsonSerializer.Serialize(new RecipeUpdateRequest(App.Recipe, App.Container.Name, OnlyIfNewer: true, Names.Count == 0 ? null : Names),
                PullJsonContext.Default.RecipeUpdateRequest);
            job.Summary = Names.Count == 0
                ? L.T($"{App.Name} auf {App.Available} aktualisieren", $"Update {App.Name} to {App.Available}")
                : L.T($"{App.Name} auf {App.Available} und {Names.Count} Container aktualisieren", $"Update {App.Name} to {App.Available} and {Names.Count} container{(Names.Count == 1 ? "" : "s")}");
        }
    }

    private static async Task<bool> AgentWorkLeftAsync(AppDbContext db, RunbookRunWave wave, RunbookRunItem item, Guid hostId, CancellationToken ct) =>
        ContainerWork.Of(wave, item, (await ContainerPlans.CandidatesAsync(db, [hostId], ct))[hostId],
            (await ContainerPlans.AppsAsync(db, wave.RunAppScripts ? [hostId] : [], ct))[hostId]).AgentActions().Count > 0;

    /// <summary>
    /// Container je Host auswählen: neues Image, passend zu den Mustern der Gruppe (bei reaktiven Läufen nur die betroffenen), und
    /// wenn die Gruppe es erlaubt Portainer-Stacks und eine App mit Update-Skript, für die es eine neue Version gibt. Hosts ohne
    /// etwas zu tun sind damit fertig, auch bei Läufen von Hand: Ein Auftrag ohne Container wäre ein Fehler.
    /// </summary>
    private static async Task<(List<RunbookRunItem> Pending, Dictionary<Guid, ContainerWork> Containers)> SelectContainersAsync(AppDbContext db, RunbookRunWave wave,
        List<RunbookRunItem> pending, Dictionary<Guid, ManagedHost> hosts, ILookup<long, StackUpdateJob> stackJobs, DateTime now, CancellationToken ct)
    {
        var hostIds = pending.Select(i => i.HostId!.Value).ToList();
        var candidates = await ContainerPlans.CandidatesAsync(db, hostIds, ct);
        var apps = await ContainerPlans.AppsAsync(db, wave.RunAppScripts ? hostIds : [], ct);
        var todo = new List<RunbookRunItem>();
        var containers = new Dictionary<Guid, ContainerWork>();
        foreach (var item in pending)
        {
            var host = hosts[item.HostId!.Value];
            var work = ContainerWork.Of(wave, item, candidates[host.Id], apps[host.Id]);
            var done = stackJobs[item.Id].ToList();
            if (done.Count > 0)
            {
                work = work with { Stacks = [] }; // jeder Stack höchstens einmal je Lauf
            }
            else if (wave.IncludePortainerStacks)
            {
                item.Note = ContainerPlans.LeftOutNote(work.Blocked);
            }

            var actions = work.AgentActions();
            if (actions.Count == 0 && work.Stacks.Count == 0)
            {
                if (done.Count > 0)
                {
                    EndStacks(item, done, now);
                }
                else
                {
                    Finish(item, RunItemStatus.Skipped, ContainerPlans.NothingToDo(work.Blocked, work.Apps), now);
                }
            }
            else if (work.Stacks.Count == 0 && actions.Any(a => !ModuleJson.Supports(host, AgentModules.Docker, a)))
            {
                Finish(item, RunItemStatus.Failed, Sentences(L.T("Der Agent auf diesem Host ist zu alt für diese Container-Updates; er aktualisiert sich gleich selbst.",
                    "The agent on this host is too old for these container updates; it will update itself shortly."), StackResults(done)), now);
            }
            else
            {
                todo.Add(item);
                containers[host.Id] = work;
            }
        }

        return (todo, containers);
    }

    /// <summary>Proxmox-Host (Hypervisor) laut Betriebssystem.</summary>
    public static bool IsHypervisor(ManagedHost host) => (host.OsName ?? "").Contains("proxmox", StringComparison.OrdinalIgnoreCase);

    /// <summary>Proxmox-Knoten einer zugeordneten VM bzw. eines Containers ("pve1/qemu/101" → "pve1"), sonst null.</summary>
    public static string? GuestNode(ManagedHost host) =>
        host.Integration?.Type == IntegrationType.Proxmox && host.ExternalId?.Split('/')[0] is { Length: > 0 } node ? node : null;

    /// <summary>Läuft die VM auf diesem Hypervisor? Proxmox nennt Knoten nach dem kurzen Hostnamen ("pve1.lan" → "pve1").</summary>
    public static bool RunsOn(ManagedHost guest, ManagedHost hypervisor) =>
        GuestNode(guest) is { } node && (Short(hypervisor.Name) == node.ToLowerInvariant() || Short(hypervisor.Hostname) == node.ToLowerInvariant());

    private static string Short(string? name) => (name ?? "").Split('.')[0].ToLowerInvariant();

    /// <summary>
    /// Reihenfolge VMs vor Hypervisor. Ein Hypervisor startet erst, wenn alle anderen Hosts seiner Gruppe fertig sind
    /// (ohne Zuordnung wissen wir nicht, welche VMs auf ihm laufen, also zuletzt) und keine seiner zugeordneten VMs gerade
    /// einen Job hat (auch aus einem anderen Plan). Eine zugeordnete VM wartet, solange ihr Hypervisor einen Job hat.
    /// </summary>
    public static async Task<List<RunbookRunItem>> GuestsBeforeHypervisorsAsync(AppDbContext db, List<RunbookRunItem> items, List<RunbookRunItem> pending,
        Dictionary<Guid, ManagedHost> hosts, CancellationToken ct)
    {
        var candidates = pending.Where(i => hosts[i.HostId!.Value] is var h && (IsHypervisor(h) || GuestNode(h) != null)).ToList();
        if (candidates.Count == 0)
        {
            return pending;
        }

        var busyIds = await db.Jobs.Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running)
            .Where(j => j.Type == JobType.Patch || j.Type == JobType.Reboot || j.Type == JobType.AppUpdate || j.Type == JobType.ContainerUpdate)
            .Select(j => j.HostId).Union(JobPlanner.UpdatingStacks(db)).ToListAsync(ct);
        var busy = busyIds.Count == 0 ? [] : await db.Hosts.Include(h => h.Integration).Where(h => busyIds.Contains(h.Id)).ToListAsync(ct);

        var ready = new List<RunbookRunItem>();
        foreach (var item in pending)
        {
            var host = hosts[item.HostId!.Value];
            if (IsHypervisor(host))
            {
                var othersOpen = items.Count(i => i != item && i.HostId is { } id && hosts.TryGetValue(id, out var other) && !IsHypervisor(other)
                                                  && i.Status is RunItemStatus.Pending or RunItemStatus.Preparing or RunItemStatus.Running or RunItemStatus.Verifying);
                if (othersOpen > 0)
                {
                    item.Message = L.T($"Wartet: Erst die übrigen Hosts der Gruppe ({othersOpen}), der Hypervisor kommt zuletzt.",
                        $"Waiting: the other hosts of the group first ({othersOpen}), the hypervisor goes last.");
                    continue;
                }

                var guestsBusy = busy.Count(g => g.Id != host.Id && RunsOn(g, host));
                if (guestsBusy > 0)
                {
                    item.Message = L.T($"Wartet: {guestsBusy} VM(s) auf diesem Hypervisor werden gerade gepatcht.",
                        $"Waiting: {guestsBusy} VM(s) on this hypervisor are being patched.");
                    continue;
                }
            }
            else if (busy.Any(h => h.Id != host.Id && IsHypervisor(h) && RunsOn(host, h)))
            {
                item.Message = L.T("Wartet: Der Hypervisor dieser VM wird gerade gepatcht.", "Waiting: this VM's hypervisor is being patched.");
                continue;
            }

            ready.Add(item);
        }

        return ready;
    }

    /// <summary>
    /// Erfolg = der Host hat sich nach Job-Ende wieder gemeldet (bei Neustart: nach dem Boot) und,
    /// falls ein Neustart erlaubt war, steht keiner mehr aus.
    /// </summary>
    private static void Verify(RunbookRunItem item, ManagedHost? host, PatchJob? job, IReadOnlyList<StackUpdateJob> stacks, RunbookRunWave wave, DateTime now)
    {
        if (host is null || (job is null && stacks.Count == 0))
        {
            Finish(item, RunItemStatus.Failed, L.T("Host oder Job nicht mehr vorhanden.", "Host or job no longer exists."), now);
            return;
        }

        var finishedAt = stacks.Select(s => s.FinishedAt).Append(job?.FinishedAt).Max();
        var reportedBack = host.LastSeenAt is { } seen && finishedAt is { } done && seen > done;
        if (!reportedBack)
        {
            if (now > item.VerifyDeadline)
            {
                Finish(item, RunItemStatus.Failed, Sentences(L.T($"Host hat sich {VerifyTimeout.TotalMinutes:0} Minuten nach dem Patch nicht zurückgemeldet.",
                    $"Host did not report back within {VerifyTimeout.TotalMinutes:0} minutes after the patch."), StackResults(stacks)), now);
            }

            return;
        }

        if (host.RebootRequired && wave.AllowReboot)
        {
            Finish(item, RunItemStatus.Failed, L.T("Neustart steht nach dem Patch weiterhin aus.", "A reboot is still pending after the patch."), now);
            return;
        }

        var note = job is null
            ? L.T("Host ist online.", "Host is online.")
            : job.Type == JobType.ContainerUpdate
            ? L.T("Container aktualisiert, Host ist online.", "Containers updated, host is online.")
            : host.RebootRequired
            ? L.T("Gepatcht, Neustart steht aus (in dieser Gruppe nicht erlaubt).", "Patched, reboot pending (not allowed in this group).")
            : job.RebootPerformed
                ? L.T("Gepatcht und neu gestartet, Host ist wieder online.", "Patched and rebooted, host is back online.")
                : L.T("Gepatcht, Host ist online.", "Patched, host is online.");
        if (job?.Status == JobStatus.SucceededWithErrors)
        {
            // Der Lauf geht weiter, aber in der Zeile steht, dass nicht alles durchging (Grund steht am Job).
            note += L.T(" Einzelne Updates ließen sich nicht installieren (siehe Job).", " Some updates could not be installed (see the job).");
        }

        Finish(item, StacksFailed(stacks) ? RunItemStatus.Failed : RunItemStatus.Succeeded, Sentences(StackResults(stacks), note, item.Note), now);
    }

    /// <summary>Prüft das Backup und startet ggf. den Snapshot. true = Host ist bereit für den Patch-Job.</summary>
    private static async Task<bool> PrepareAsync(RunbookRunItem item, ManagedHost host, RunbookRunWave wave, IRunbookPreparation? preparation, DateTime now, CancellationToken ct)
    {
        if (item.SnapshotTakenAt is not null)
        {
            return true; // Snapshot fertig, Backup wurde davor geprüft
        }

        if (preparation is null)
        {
            Finish(item, RunItemStatus.Failed, L.T("Snapshots/Backup-Prüfung sind nicht verfügbar.", "Snapshots/backup check are not available."), now);
            return false;
        }

        try
        {
            if (wave.RequireBackupWithinHours is { } hours)
            {
                var last = await preparation.LastBackupAsync(host, ct);
                if (last is null || now - last > TimeSpan.FromHours(hours))
                {
                    Finish(item, RunItemStatus.Failed, last is null
                        ? L.T("Vorbedingung: kein Backup gefunden.", "Precondition: no backup found.")
                        : L.T($"Vorbedingung: letztes Backup {last:yyyy-MM-dd HH:mm} UTC ist älter als {hours} Std.",
                            $"Precondition: last backup {last:yyyy-MM-dd HH:mm} UTC is older than {hours} h."), now);
                    return false;
                }
            }

            if (!wave.SnapshotBeforePatch)
            {
                return true;
            }

            var name = SnapshotNames.For(now);
            item.PendingTask = await preparation.StartSnapshotAsync(host, name, null, ct);
            item.SnapshotName = name;
            item.Status = RunItemStatus.Preparing;
            item.StartedAt = now;
            item.PrepareDeadline = now + PrepareTimeout;
            item.Message = L.T($"Snapshot {name} läuft …", $"Snapshot {name} in progress …");
            return false;
        }
        catch (IntegrationException ex)
        {
            Finish(item, RunItemStatus.Failed, L.T($"Vorbereitung fehlgeschlagen: {ex.Message}", $"Preparation failed: {ex.Message}"), now);
            return false;
        }
    }

    private static async Task PollPreparationAsync(RunbookRunItem item, ManagedHost? host, IRunbookPreparation? preparation, DateTime now, CancellationToken ct)
    {
        if (host is null || preparation is null || item.PendingTask is null)
        {
            Finish(item, RunItemStatus.Failed, L.T("Snapshot-Status nicht abrufbar.", "Cannot query snapshot status."), now);
            return;
        }

        ProviderTaskStatus status;
        try
        {
            status = await preparation.GetTaskAsync(host, item.PendingTask, ct);
        }
        catch (IntegrationException ex)
        {
            status = new ProviderTaskStatus(ProviderTaskState.Running, ex.Message); // kurz nicht erreichbar: weiter warten bis zum Timeout
        }

        switch (status.State)
        {
            case ProviderTaskState.Succeeded:
                item.Status = RunItemStatus.Pending;
                item.PendingTask = null;
                item.SnapshotTakenAt = now;
                item.PrepareDeadline = null;
                item.Message = L.T($"Snapshot {item.SnapshotName} erstellt.", $"Snapshot {item.SnapshotName} created.");
                await preparation.PruneSnapshotsAsync(host, ct);
                break;
            case ProviderTaskState.Failed:
                Finish(item, RunItemStatus.Failed, L.T($"Snapshot fehlgeschlagen: {status.Error}", $"Snapshot failed: {status.Error}"), now);
                break;
            default:
                if (item.PrepareDeadline is { } deadline && now > deadline)
                {
                    Finish(item, RunItemStatus.Failed, L.T("Snapshot nicht rechtzeitig fertig geworden.", "Snapshot did not finish in time."), now);
                }

                break;
        }
    }

    /// <summary>Lauf abschließen: fehlgeschlagen, wenn ein Host fehlschlug oder nicht gestartet wurde, sonst erfolgreich.</summary>
    private static void Complete(RunbookRun run, DateTime now, int notStarted)
    {
        var failedTotal = run.Items.Count(i => i.Status == RunItemStatus.Failed);
        var skippedTotal = run.Items.Count(i => i.Status == RunItemStatus.Skipped) - notStarted;
        var succeededTotal = run.Items.Count(i => i.Status == RunItemStatus.Succeeded);
        run.Status = failedTotal > 0 || notStarted > 0 ? RunStatus.Failed : RunStatus.Succeeded;
        run.FinishedAt = now;
        run.ResumeAt = null;
        if (run.Status == RunStatus.Succeeded && succeededTotal == 0)
        {
            run.Message = L.T($"Nichts zu tun: {skippedTotal} übersprungen.", $"Nothing to do: {skippedTotal} skipped.");
            return;
        }

        run.Message = L.T(
            $"{succeededTotal} erfolgreich" +
            (failedTotal > 0 ? $", {failedTotal} fehlgeschlagen" : "") +
            (skippedTotal > 0 ? $", {skippedTotal} übersprungen" : "") +
            (notStarted > 0 ? $", {notStarted} nicht gestartet (Wartungsfenster vorbei, nächstes Fenster holt sie nach)" : "") + ".",
            $"{succeededTotal} succeeded" +
            (failedTotal > 0 ? $", {failedTotal} failed" : "") +
            (skippedTotal > 0 ? $", {skippedTotal} skipped" : "") +
            (notStarted > 0 ? $", {notStarted} not started (maintenance window over, the next window catches up)" : "") + ".");
    }

    /// <summary>
    /// „Weitermachen“ und das Fenster ist vorbei: nicht anhalten (ein angehaltener Lauf blockiert alle weiteren Fenster des
    /// Plans), sondern offene Hosts als nicht gestartet markieren und abschließen. Das nächste Fenster startet neu.
    /// </summary>
    private static void EndAtWindowClose(RunbookRun run, ILookup<long, StackUpdateJob> stackJobs, DateTime now)
    {
        var open = run.Items.Where(i => i.Status == RunItemStatus.Pending).ToList();
        foreach (var item in open)
        {
            // Stacks schon ausgerollt, die übrigen Container kamen nicht mehr dran
            var stacks = stackJobs[item.Id].ToList();
            Finish(item, StacksFailed(stacks) ? RunItemStatus.Failed : RunItemStatus.Skipped, Sentences(StackResults(stacks), stacks.Count == 0
                ? L.T("Nicht gestartet: Wartungsfenster vorbei.", "Not started: maintenance window over.")
                : L.T("Übrige Container nicht gestartet: Wartungsfenster vorbei.", "Remaining containers not started: maintenance window over.")), now);
        }

        Complete(run, now, open.Count(i => i.Status == RunItemStatus.Skipped));
    }

    private static void Finish(RunbookRunItem item, RunItemStatus status, string message, DateTime now)
    {
        item.Status = status;
        item.Message = message;
        item.FinishedAt = now;
        item.VerifyDeadline = null;
    }

    private static string WaitingForApproval(string wave) =>
        L.T($"Wartet auf Freigabe für Gruppe „{wave}“.", $"Waiting for approval of group \"{wave}\".");

    private static void Pause(RunbookRun run, string message)
    {
        run.Status = RunStatus.Paused;
        run.Message = message;
    }

    // --- Eingriffe aus dem Dashboard ----------------------------------------------------------------

    /// <summary>Angehaltenen Lauf fortsetzen: Fehler der aktuellen Welle gelten als bestätigt, Fenstergrenze entfällt.</summary>
    public static string? Continue(RunbookRun run)
    {
        if (run.Status != RunStatus.Paused)
        {
            return L.T("Nur angehaltene Läufe können fortgesetzt werden.", "Only paused runs can be continued.");
        }

        run.AcknowledgedWave = run.CurrentWave;
        run.NotAfter = null;
        run.Status = RunStatus.Running;
        run.Message = null;
        return null;
    }

    public static string? Approve(RunbookRun run)
    {
        if (run.Status != RunStatus.WaitingApproval)
        {
            return L.T("Der Lauf wartet nicht auf eine Freigabe.", "The run is not waiting for approval.");
        }

        run.Waves.Single(w => w.Order == run.CurrentWave).Approved = true;
        run.Status = RunStatus.Running;
        run.Message = null;
        return null;
    }

    /// <summary>Abbrechen: geplante Jobs des Laufs zurückziehen. Laufende Jobs laufen zu Ende (halbes apt ist schlimmer).</summary>
    public static async Task<string?> CancelAsync(AppDbContext db, RunbookRun run, DateTime now, CancellationToken ct)
    {
        if (!IsActive(run.Status))
        {
            return L.T("Der Lauf ist bereits beendet.", "The run has already finished.");
        }

        var jobIds = run.Items.Where(i => i.JobId != null).Select(i => i.JobId!.Value).ToList();
        var queued = await db.Jobs.Where(j => j.Status == JobStatus.Queued && jobIds.Contains(j.Id)).Select(j => j.Id).ToListAsync(ct);
        var withdrawn = new HashSet<Guid>();
        foreach (var jobId in queued)
        {
            // Nur, solange noch geplant: hat der Agent den Job gerade abgeholt, läuft er zu Ende (Fall "Running" unten).
            if (await JobPlanner.TryWithdrawAsync(db, jobId, L.T("Patch-Plan abgebrochen.", "Patch plan cancelled."), now, ct))
            {
                withdrawn.Add(jobId);
            }
        }

        // Wartende Stack-Updates ebenso: geprüft und gesetzt in einer Anweisung, siehe PortainerStackUpdates.RunAsync
        var itemIds = run.Items.Select(i => i.Id).ToList();
        var cancelled = L.T("Patch-Plan abgebrochen.", "Patch plan cancelled.");
        await db.StackUpdateJobs.Where(j => j.Status == JobStatus.Queued && j.RunItemId != null && itemIds.Contains(j.RunItemId.Value))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Cancelled).SetProperty(j => j.FinishedAt, now).SetProperty(j => j.Summary, cancelled), ct);
        var stackJobs = await StackJobsAsync(db, run.Items, ct);

        foreach (var item in run.Items)
        {
            var stacks = stackJobs[item.Id].ToList();
            switch (item.Status)
            {
                case RunItemStatus.Pending:
                case RunItemStatus.Running when item.JobId is { } id && withdrawn.Contains(id):
                case RunItemStatus.Running when item.JobId is null && stacks.Count > 0 && stacks.All(s => s.Status != JobStatus.Running):
                    Finish(item, RunItemStatus.Skipped, Sentences(cancelled, StackResults(stacks.Where(s => s.Status != JobStatus.Cancelled).ToList())), now);
                    break;
                case RunItemStatus.Running when item.JobId is null && stacks.Count > 0:
                    Finish(item, RunItemStatus.Skipped, L.T("Patch-Plan abgebrochen; der laufende Stack wird zu Ende ausgerollt (siehe Inventar → Stacks).",
                        "Patch plan cancelled; the running stack update completes (see Inventory → Stacks)."), now);
                    break;
                case RunItemStatus.Preparing:
                    Finish(item, RunItemStatus.Skipped, L.T($"Patch-Plan abgebrochen; Snapshot {item.SnapshotName} bleibt erhalten.",
                        $"Patch plan cancelled; snapshot {item.SnapshotName} is kept."), now);
                    break;
                case RunItemStatus.Running or RunItemStatus.Verifying:
                    // Der Agent patcht bereits: das lässt sich nicht stoppen, Ergebnis steht im Job-Log.
                    Finish(item, RunItemStatus.Skipped, L.T("Patch-Plan abgebrochen; der laufende Patch wird zu Ende geführt (siehe Job-Log).",
                        "Patch plan cancelled; the running patch completes (see job log)."), now);
                    break;
            }
        }

        run.Status = RunStatus.Cancelled;
        run.FinishedAt = now;
        run.Message = L.T("Abgebrochen.", "Cancelled.");
        return null;
    }

    // --- Zeitplan -------------------------------------------------------------------------------------

    private static async Task ScheduleAsync(AppDbContext db, TimeZoneInfo zone, DateTime now, CancellationToken ct)
    {
        // Bei reaktiven Plänen ist der Zeitplan nur das erlaubte Zeitfenster, siehe ReactivePlans
        var runbooks = await db.Runbooks.Where(r => !r.Reactive && r.ScheduleEnabled && r.ScheduleDays != MaintenanceDays.None).ToListAsync(ct);
        foreach (var runbook in runbooks)
        {
            if (MaintenanceWindow.Current(runbook.ScheduleDays, runbook.ScheduleStart, runbook.ScheduleDurationMinutes, now, zone) is not { } window
                || runbook.LastWindowStart == window.StartUtc)
            {
                continue;
            }

            runbook.LastWindowStart = window.StartUtc;
            var members = (await PatchPlans.MembersAsync(db, runbook, ct)).Keys.ToList();
            var siteIds = await db.Hosts.Where(h => members.Contains(h.Id)).Select(h => h.SiteId).Distinct().ToListAsync(ct);
            if (await PatchRules.ActiveFreezeAsync(db, siteIds, now, ct) is { } freeze)
            {
                runbook.LastWindowNote = L.T("Nicht gestartet: ", "Not started: ") + PatchRules.FreezeNote(freeze);
                continue;
            }

            try
            {
                await StartRunAsync(db, runbook.Id, AutoPatchScheduler.Actor, now, window.EndUtc, ct);
                runbook.LastWindowNote = L.T("Lauf gestartet.", "Run started.");
                db.AuditEntries.Add(new AuditEntry { Actor = AutoPatchScheduler.Actor, Action = "runbook.run-started", Details = runbook.Name });
            }
            catch (InvalidOperationException ex)
            {
                runbook.LastWindowNote = L.T($"Nicht gestartet: {ex.Message}", $"Not started: {ex.Message}");
            }
        }
    }
}
