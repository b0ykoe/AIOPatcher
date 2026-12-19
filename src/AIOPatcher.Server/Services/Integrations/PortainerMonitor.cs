using System.Text.Json;
using System.Threading.Channels;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Server.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Integrations;

/// <summary>
/// Fragt Portainer alle 30 Minuten ab (Umgebungen, Stacks, Container) und lässt die Images der Stacks wie Host-Container bei der
/// Registry prüfen (gleicher Zwischenspeicher je Image). Neue veraltete Stacks werden gemeldet.
/// </summary>
public sealed class PortainerMonitor(IServiceScopeFactory scopes, PortainerClientFactory clients, Notifier notifier, FeatureFlags features,
    ILogger<PortainerMonitor> logger, ScanSchedule? schedule = null, ContainerUpdateService? imageChecks = null) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                foreach (var integration in await db.Integrations.Where(i => i.Type == IntegrationType.Portainer && i.Enabled).ToListAsync(stoppingToken))
                {
                    await RefreshAsync(db, integration, stoppingToken);
                }
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Portainer monitor failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Zustand abfragen und speichern. Fehler landen in Integration.LastError (der letzte Zustand bleibt stehen).</summary>
    /// <param name="forceImageCheck">Alle Images sofort bei der Registry prüfen statt erst im Intervall.</param>
    /// <param name="forceStack">Nur die Images dieses Stacks sofort prüfen.</param>
    public async Task<PortainerStatus?> RefreshAsync(AppDbContext db, Integration integration, CancellationToken ct, bool forceImageCheck = false, int? forceStack = null)
    {
        PortainerStatus? status = null;
        try
        {
            var previous = Parse(integration.StatusJson);
            using (var client = clients.For(integration))
            {
                status = await client.GetStatusAsync(DateTime.UtcNow, ct);
            }

            var references = status.Stacks.SelectMany(s => s.Containers).Select(c => c.Reference).OfType<string>().Distinct().ToList();
            if (imageChecks is not null && features.IsOn(Feature.ContainerChecks) && references.Count > 0)
            {
                var interval = forceImageCheck ? TimeSpan.FromMinutes(1) : schedule?.ImageCheckInterval(null) ?? TimeSpan.FromHours(ScanSchedule.DefaultHours);
                await imageChecks.CheckReferencesAsync(db, references, interval, DateTime.UtcNow, ct);
                if (!forceImageCheck && status.Stacks.FirstOrDefault(s => s.Id == forceStack) is { } stack)
                {
                    await imageChecks.CheckReferencesAsync(db, stack.Containers.Select(c => c.Reference).OfType<string>(), TimeSpan.FromMinutes(1), DateTime.UtcNow, ct);
                }
            }

            var checks = await ChecksAsync(db, references, ct);
            // Nur was sich ausrollen lässt: Wer eine Nachricht bekommt, soll das Update auch finden
            var outdated = PortainerHostStacks.Updates(integration.Enabled, status, checks);
            status = status with { OutdatedStacks = outdated.Select(s => s.Id).ToList() };
            integration.StatusJson = JsonSerializer.Serialize(status, Json);
            integration.LastError = null;

            var known = previous?.OutdatedStacks ?? [];
            var fresh = outdated.Where(s => !known.Contains(s.Id)).ToList();
            if (fresh.Count > 0)
            {
                notifier.Publish(new Notification(NotificationEvents.ContainerUpdates,
                    L.T($"Portainer {integration.Name}: neue Images für {fresh.Count} Stack(s)", $"Portainer {integration.Name}: new images for {fresh.Count} stack(s)"),
                    string.Join(", ", fresh.Take(10).Select(s => s.Name)) + (fresh.Count > 10 ? ", …" : ""),
                    NotificationSeverity.Info, integration.SiteId, LinkPath: "/inventory?tab=stacks"));
            }
        }
        catch (IntegrationException ex)
        {
            integration.LastError = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
        }

        integration.LastCheckAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return status;
    }

    public static async Task<Dictionary<string, ImageCheck>> ChecksAsync(AppDbContext db, IReadOnlyCollection<string> references, CancellationToken ct) =>
        references.Count == 0 ? [] : await db.ImageChecks.AsNoTracking().Where(c => references.Contains(c.Reference)).ToDictionaryAsync(c => c.Reference, ct);

    public static PortainerStatus? Parse(string? statusJson)
    {
        if (string.IsNullOrEmpty(statusJson))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<PortainerStatus>(statusJson, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// Führt Stack-Updates nacheinander aus (Warteschlange im Speicher, Zustand in <see cref="StackUpdateJob"/>). Nach einem Neustart
/// des Servers laufen wartende Jobs weiter; unterbrochene gelten als fehlgeschlagen.
/// </summary>
public sealed class PortainerStackUpdates(IServiceScopeFactory scopes, PortainerClientFactory clients, PortainerMonitor monitor, Notifier notifier,
    ILogger<PortainerStackUpdates> logger, FeatureFlags? features = null) : BackgroundService
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> _waiting = new();

    /// <summary>So frisch muss die Registry-Prüfung ausgenommener Container vor dem Ausrollen sein.</summary>
    private static readonly TimeSpan FreshCheck = TimeSpan.FromMinutes(5);

    /// <summary>Wartezeit, bis Docker die neuen Container meldet, bevor ein zweites Mal eingelesen wird (Tests: 0).</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>Anstellen. Steht der Job schon in der Schlange, passiert nichts: Patch-Pläne stellen ihre wartenden Jobs in jedem Takt an.</summary>
    public void Enqueue(Guid jobId)
    {
        if (_waiting.TryAdd(jobId, 0))
        {
            _queue.Writer.TryWrite(jobId);
        }
    }

    /// <summary>
    /// "Stack aktualisieren" von Hand vormerken (Stacks-Seite, Containers-Reiter, Sicherheitsseite): überall dieselben Absagen.
    /// Der Aufrufer speichert und stellt den Job danach mit <see cref="Enqueue"/> an. Refused: warum nicht.
    /// </summary>
    public static async Task<(StackUpdateJob? Job, string? Refused)> PlanAsync(AppDbContext db, Guid integrationId, PortainerStack stack, string requestedBy, AuditLog? audit, CancellationToken ct)
    {
        var integration = await db.Integrations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == integrationId, ct);
        if (integration is not { Enabled: true })
        {
            return (null, L.T("Die Integration ist deaktiviert.", "The integration is disabled."));
        }

        if (stack.Type == PortainerClient.KubernetesStack)
        {
            return (null, L.T("Kubernetes-Stacks werden nicht unterstützt.", "Kubernetes stacks are not supported."));
        }

        // Das Update risse genau den ab, der es ausführt: Der Stack bliebe halb aktualisiert stehen.
        if (PortainerHostStacks.IsSelf(stack))
        {
            return (null, L.T("Der Stack enthält AIOPatcher oder Portainer selbst; das Update würde sich mittendrin abschalten. Bitte von Hand aktualisieren.",
                "The stack contains AIOPatcher or Portainer itself; the update would switch itself off halfway. Please update it by hand."));
        }

        if (await PatchRules.ActiveFreezeAsync(db, integration.SiteId is { } siteId ? [siteId] : [], DateTime.UtcNow, ct) is { } freeze)
        {
            return (null, PatchRules.FreezeNote(freeze));
        }

        if (await db.StackUpdateJobs.AnyAsync(j => j.IntegrationId == integrationId && j.StackId == stack.Id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct))
        {
            return (null, L.T("Für diesen Stack läuft bereits ein Update.", "An update for this stack is already queued or running."));
        }

        var job = new StackUpdateJob
        {
            IntegrationId = integrationId,
            StackId = stack.Id,
            EnvironmentId = stack.EnvironmentId,
            StackName = stack.Name.Length > 200 ? stack.Name[..200] : stack.Name,
            RequestedBy = requestedBy,
        };
        db.StackUpdateJobs.Add(job);
        audit?.Add("portainer.stack-update", $"{integration.Name}: {stack.Name} (stack {stack.Id}, environment {stack.EnvironmentId})", siteId: integration.SiteId);
        return (job, null);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            _waiting.TryRemove(id, out _);
            try
            {
                using var scope = scopes.CreateScope();
                await RunAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), id, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Portainer stack update {JobId} failed", id);
            }
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var job in await db.StackUpdateJobs.Where(j => j.Status == JobStatus.Running).ToListAsync(ct))
        {
            job.Status = JobStatus.Failed;
            job.FinishedAt = DateTime.UtcNow;
            job.Summary = L.T("Unterbrochen (Server neu gestartet). Stand bitte in Portainer prüfen.", "Interrupted (server restarted). Please check in Portainer.");
        }

        await db.SaveChangesAsync(ct);
        foreach (var id in await db.StackUpdateJobs.Where(j => j.Status == JobStatus.Queued).OrderBy(j => j.CreatedAt).Select(j => j.Id).ToListAsync(ct))
        {
            Enqueue(id);
        }
    }

    /// <summary>
    /// Einen Job ausführen: Stack neu ausrollen, danach Portainer neu einlesen (neue Digests, Badge verschwindet). Der Job gilt
    /// erst als fertig, wenn der neue Stand gelesen ist – so zeigt die Stacks-Seite direkt nach dem Job das neue Image.
    /// Jobs aus Patch-Plänen halten sich an Fenster und Notaus und sehen vorher nach, was Portainer wirklich ziehen würde.
    /// </summary>
    public async Task RunAsync(AppDbContext db, Guid jobId, CancellationToken ct)
    {
        var job = await db.StackUpdateJobs.Include(j => j.Integration).FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is not { Status: JobStatus.Queued } || job.Integration is not { } integration)
        {
            return;
        }

        var planned = JobPlanner.IsAutomated(job.RequestedBy);
        if (planned && job.RunItemId is null)
        {
            await EndAsync(JobStatus.Cancelled, L.T("Nicht gestartet: Der Patch-Plan wurde gelöscht.", "Not started: the patch plan was deleted."));
            return;
        }

        if (job.NotAfter <= DateTime.UtcNow)
        {
            await EndAsync(JobStatus.Cancelled, L.T("Nicht gestartet: Wartungsfenster vorbei.", "Not started: maintenance window over."));
            return;
        }

        if (planned && features?.IsOn(Feature.Automation) == false)
        {
            return; // Notaus: liegen lassen, der Plan stellt ihn wieder an oder er verfällt am Fensterende
        }

        if (planned && features?.IsOn(Feature.AppUpdates) == false)
        {
            await EndAsync(JobStatus.Failed, FeatureFlags.DisabledMessage(Feature.AppUpdates));
            return;
        }

        // Beanspruchen in einer Anweisung: Ein gleichzeitig abgebrochener Plan nimmt den Job sonst zurück, während er läuft
        var startedAt = DateTime.UtcNow;
        if (await db.StackUpdateJobs.Where(j => j.Id == jobId && j.Status == JobStatus.Queued)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, JobStatus.Running).SetProperty(j => j.StartedAt, startedAt), ct) != 1)
        {
            await db.Entry(job).ReloadAsync(ct);
            return;
        }

        await db.Entry(job).ReloadAsync(ct);

        var lines = new List<string>();
        void Log(string line)
        {
            lines.Add($"{DateTime.UtcNow:HH:mm:ss} {line}");
            var text = string.Join('\n', lines);
            job.Log = text.Length > StackUpdateJob.MaxLog ? text[^StackUpdateJob.MaxLog..] : text;
        }

        async Task EndAsync(JobStatus result, string text)
        {
            job.Status = result;
            job.Summary = text.Length > 500 ? text[..500] : text;
            job.FinishedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }

        Log(L.T($"Start: Stack {job.StackName} (ID {job.StackId}, Umgebung {job.EnvironmentId}) über {integration.Name}",
            $"Start: stack {job.StackName} (ID {job.StackId}, environment {job.EnvironmentId}) via {integration.Name}"));
        await db.SaveChangesAsync(ct);

        if (planned && await PrecheckAsync(db, integration, job, Log, ct) is { } stop)
        {
            await EndAsync(stop.Status, stop.Summary);
            return;
        }

        // Vor dem Ausrollen feststellen: Danach haben die Container neue IDs
        var hosts = await HostsOfAsync(db, integration, job, ct);
        JobStatus status;
        string? summary;
        try
        {
            using var client = clients.For(integration);
            summary = await client.RedeployAsync(job.StackId, job.EnvironmentId, Log, ct);
            status = JobStatus.Succeeded;
        }
        catch (IntegrationException ex)
        {
            Log(ex.Message);
            status = JobStatus.Failed;
            summary = ex.Message.Length > 500 ? ex.Message[..500] : ex.Message;
        }

        // Auch nach einem Fehler: Portainer kann einen Teil der Container schon neu angelegt haben
        var changedAt = DateTime.UtcNow;
        await db.Hosts.Where(h => hosts.Contains(h.Id)).ExecuteUpdateAsync(s => s.SetProperty(h => h.ContainersRequestedAt, changedAt), ct);

        // Noch als "läuft" einlesen: die Seite fragt bei laufendem Job häufiger nach und hat den neuen Stand damit sofort.
        if (status == JobStatus.Succeeded)
        {
            await SettleAsync(db, integration, job.StackId, Log, ct);
        }

        job.Status = status;
        job.Summary = summary;
        job.FinishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        notifier.Publish(new Notification(status == JobStatus.Succeeded ? NotificationEvents.JobSucceeded : NotificationEvents.JobFailed,
            status == JobStatus.Succeeded
                ? L.T($"Stack {job.StackName} aktualisiert", $"Stack {job.StackName} updated")
                : L.T($"Stack {job.StackName}: Update fehlgeschlagen", $"Stack {job.StackName}: update failed"),
            $"Portainer {integration.Name}: {summary}",
            status == JobStatus.Succeeded ? NotificationSeverity.Info : NotificationSeverity.Warning, integration.SiteId, LinkPath: "/inventory?tab=stacks"));
    }

    /// <summary>
    /// Unmittelbar vor einem Stack-Update aus einem Patch-Plan: Seit der Auswahl kann sich etwas geändert haben (länger gewartet,
    /// von Hand aktualisiert, neues Image für die ausgenommene Datenbank). null = ausrollen.
    /// </summary>
    private async Task<(JobStatus Status, string Summary)?> PrecheckAsync(AppDbContext db, Integration integration, StackUpdateJob job, Action<string> log, CancellationToken ct)
    {
        log(L.T("Stand in Portainer und Images bei der Registry prüfen …", "Checking the state in Portainer and the images in the registry …"));
        if (await monitor.RefreshAsync(db, integration, ct, forceStack: job.StackId) is not { } status)
        {
            return Stop(JobStatus.Failed, integration.LastError ?? L.T("Portainer ist nicht erreichbar.", "Portainer is not reachable."));
        }

        if (status.Stacks.FirstOrDefault(s => s.Id == job.StackId && s.EnvironmentId == job.EnvironmentId) is not { } stack)
        {
            return Stop(JobStatus.Failed, L.T("Den Stack gibt es in Portainer nicht mehr.", "The stack no longer exists in Portainer."));
        }

        if (stack.Status == PortainerClient.StatusInactive)
        {
            return Stop(JobStatus.Rejected, L.T("Nicht ausgerollt: Der Stack wurde inzwischen in Portainer angehalten.",
                "Not redeployed: the stack has been stopped in Portainer in the meantime."));
        }

        var checks = await PortainerMonitor.ChecksAsync(db, stack.Containers.Select(c => c.Reference).OfType<string>().Distinct().ToList(), ct);
        if (stack.Containers.All(c => c.Reference is null || PortainerClient.IsOutdated(c, checks) == false))
        {
            return Stop(JobStatus.Rejected, L.T("Nicht ausgerollt: Alle Images sind inzwischen aktuell.", "Not redeployed: all images are up to date by now."));
        }

        var kept = (job.KeepContainers ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);
        foreach (var container in stack.Containers.Where(c => c.Reference is not null && kept.Contains(c.Name)))
        {
            var outdated = PortainerClient.IsOutdated(container, checks);
            if (outdated == true)
            {
                return Stop(JobStatus.Rejected, L.T($"Nicht ausgerollt: {container.Name} ist vom Plan ausgenommen, bekäme aber auch ein neues Image.",
                    $"Not redeployed: {container.Name} is excluded from the plan but would get a new image too."));
            }

            if (outdated is null || checks[container.Reference!] is not { Error: null } check || DateTime.UtcNow - check.CheckedAt > FreshCheck)
            {
                return Stop(JobStatus.Rejected, L.T($"Nicht ausgerollt: {container.Name} ist vom Plan ausgenommen, und ob es dafür ein neues Image gibt, ließ sich nicht prüfen.",
                    $"Not redeployed: {container.Name} is excluded from the plan, and whether there is a new image for it could not be checked."));
            }
        }

        return null;

        (JobStatus, string)? Stop(JobStatus result, string reason)
        {
            log(reason);
            return (result, reason);
        }
    }

    /// <summary>Hosts mit Agent, auf denen Container des Stacks laufen: Sie sollen ihre Container danach gleich neu melden.</summary>
    private static async Task<List<Guid>> HostsOfAsync(AppDbContext db, Integration integration, StackUpdateJob job, CancellationToken ct)
    {
        var ids = PortainerMonitor.Parse(integration.StatusJson)?.Stacks.FirstOrDefault(s => s.Id == job.StackId)?.Containers.Select(c => c.Id).OfType<string>().ToList() ?? [];
        return ids.Count == 0 ? [] : await db.Containers.Where(c => c.ContainerId != null && ids.Contains(c.ContainerId)).Select(c => c.HostId).Distinct().ToListAsync(ct);
    }

    /// <summary>
    /// Nach dem Ausrollen: Portainer neu einlesen und die Images des Stacks sofort bei der Registry prüfen. Ohne
    /// die Registry-Abfrage bliebe der Digest der letzten Runde stehen, und ein Stack, dessen Image inzwischen weiterzog, stünde
    /// trotz Update weiter auf "veraltet". Meldet Docker noch die alten Container, wird nach <see cref="SettleDelay"/> erneut gelesen.
    /// </summary>
    private async Task SettleAsync(AppDbContext db, Integration integration, int stackId, Action<string> log, CancellationToken ct)
    {
        log(L.T("Portainer neu einlesen und Images bei der Registry prüfen …", "Reading Portainer again and checking the images in the registry …"));
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            PortainerStatus? status;
            try
            {
                status = await monitor.RefreshAsync(db, integration, ct, forceStack: stackId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Das Update selbst ist durch: der Job bleibt erfolgreich, der nächste Abruf holt den Stand nach.
                logger.LogWarning(ex, "Reading Portainer {Integration} after the stack update failed", integration.Name);
                log(L.T("Neu einlesen fehlgeschlagen; der nächste Abruf holt den Stand nach.",
                    "Reading Portainer again failed; the next check picks up the new state."));
                return;
            }

            if (status?.OutdatedStacks?.Contains(stackId) != true)
            {
                return;
            }

            if (attempt == 1)
            {
                log(L.T("Der Stack meldet noch das alte Image, gleich noch einmal nachsehen …", "The stack still reports the old image, checking again shortly …"));
                await Task.Delay(SettleDelay, ct);
            }
            else
            {
                log(L.T("Portainer meldet weiterhin ein älteres Image als die Registry.", "Portainer still reports an older image than the registry."));
            }
        }
    }
}
