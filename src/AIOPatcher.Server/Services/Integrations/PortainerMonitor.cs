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
    public async Task<PortainerStatus?> RefreshAsync(AppDbContext db, Integration integration, CancellationToken ct, bool forceImageCheck = false)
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
            }

            var checks = await ChecksAsync(db, references, ct);
            var outdated = status.Stacks.Where(s => s.Containers.Any(c => PortainerClient.IsOutdated(c, checks) == true)).ToList();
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
    ILogger<PortainerStackUpdates> logger) : BackgroundService
{
    private readonly Channel<Guid> _queue = Channel.CreateUnbounded<Guid>();

    /// <summary>Wartezeit, bis Docker die neuen Container meldet, bevor ein zweites Mal eingelesen wird (Tests: 0).</summary>
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromSeconds(10);

    public void Enqueue(Guid jobId) => _queue.Writer.TryWrite(jobId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        await foreach (var id in _queue.Reader.ReadAllAsync(stoppingToken))
        {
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
    /// </summary>
    public async Task RunAsync(AppDbContext db, Guid jobId, CancellationToken ct)
    {
        var job = await db.StackUpdateJobs.Include(j => j.Integration).FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is not { Status: JobStatus.Queued } || job.Integration is not { } integration)
        {
            return;
        }

        var lines = new List<string>();
        void Log(string line)
        {
            lines.Add($"{DateTime.UtcNow:HH:mm:ss} {line}");
            var text = string.Join('\n', lines);
            job.Log = text.Length > StackUpdateJob.MaxLog ? text[^StackUpdateJob.MaxLog..] : text;
        }

        job.Status = JobStatus.Running;
        job.StartedAt = DateTime.UtcNow;
        Log(L.T($"Start: Stack {job.StackName} (ID {job.StackId}, Umgebung {job.EnvironmentId}) über {integration.Name}",
            $"Start: stack {job.StackName} (ID {job.StackId}, environment {job.EnvironmentId}) via {integration.Name}"));
        await db.SaveChangesAsync(ct);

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
    /// Nach dem Ausrollen: Portainer neu einlesen und die Images sofort bei der Registry prüfen – genau wie "Neu einlesen". Ohne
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
                status = await monitor.RefreshAsync(db, integration, ct, forceImageCheck: true);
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
