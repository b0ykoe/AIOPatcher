using System.Security.Claims;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

public static class JobEndpoints
{
    public sealed record CreateJobRequest(JobType Type, PatchScope Scope = PatchScope.Security, bool AllowReboot = false, bool RemoveOldKernels = false);

    /// <param name="Ahead">Wartender Job: wie viele auf diesem Host vorher dran sind, der laufende eingeschlossen.</param>
    public sealed record JobDto(
        Guid Id,
        Guid HostId,
        string HostName,
        string SiteName,
        JobType Type,
        PatchScope Scope,
        bool AllowReboot,
        JobStatus Status,
        string RequestedBy,
        DateTime CreatedAt,
        DateTime? StartedAt,
        DateTime? FinishedAt,
        string? Summary,
        bool RebootPerformed,
        DateTime? NotAfter,
        bool RemoveOldKernels = false,
        DateTime? AcknowledgedAt = null,
        string? AcknowledgedBy = null,
        int Ahead = 0);

    public sealed record JobLogLineDto(long Id, DateTime Timestamp, string Text);

    /// <param name="Ahead">Wartender Job: die Jobs, die auf diesem Host vorher dran sind, in ihrer Reihenfolge.</param>
    public sealed record JobDetailDto(JobDto Job, IReadOnlyList<JobLogLineDto> Lines, IReadOnlyList<JobDto> Ahead);

    public static void MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        var op = api.MapGroup("").RequireAuthorization(UserAccounts.OperatorPolicy);
        op.MapPost("/hosts/{hostId:guid}/jobs", CreateJob);
        op.MapPost("/jobs/bulk", CreateJobsBulk);
        api.MapGet("/jobs", ListJobs);
        api.MapGet("/jobs/{id:guid}", GetJob);
        op.MapPost("/jobs/{id:guid}/cancel", CancelJob);
        op.MapPost("/jobs/{id:guid}/acknowledge", AcknowledgeJob);
        op.MapDelete("/jobs/{id:guid}/acknowledge", UnacknowledgeJob);
        op.MapPost("/jobs/acknowledge-failed", AcknowledgeFailed);
    }

    public static IQueryable<JobDto> Project(IQueryable<PatchJob> jobs) =>
        jobs.Select(j => new JobDto(
            j.Id, j.HostId, j.Host!.Name, j.Host.Site!.Name, j.Type, j.Scope, j.AllowReboot, j.Status,
            j.RequestedBy, j.CreatedAt, j.StartedAt, j.FinishedAt, j.Summary, j.RebootPerformed, j.NotAfter, j.RemoveOldKernels,
            j.AcknowledgedAt, j.AcknowledgedBy,
            j.Status == JobStatus.Queued
                ? j.Host.Jobs.Count(o => o.Status == JobStatus.Running || o.Status == JobStatus.Queued && o.CreatedAt < j.CreatedAt)
                : 0));

    /// <summary>Was auf dem Host vor diesem wartenden Job dran ist; leer, wenn er als Nächster kommt oder nicht mehr wartet.</summary>
    public static async Task<IReadOnlyList<JobDto>> AheadAsync(AppDbContext db, JobDto job, CancellationToken ct) =>
        job is not { Status: JobStatus.Queued, Ahead: > 0 }
            ? []
            : (await Project(db.Jobs.Where(o => o.HostId == job.HostId && (o.Status == JobStatus.Running || o.Status == JobStatus.Queued && o.CreatedAt < job.CreatedAt)))
                .ToListAsync(ct))
                .OrderBy(o => o.Status == JobStatus.Running ? 0 : 1).ThenBy(o => o.CreatedAt).ToList();

    private static IResult? CheckFeature(JobType type, FeatureFlags features) => type switch
    {
        JobType.Patch when !features.IsOn(Feature.PatchJobs) => Results.Problem(FeatureFlags.DisabledMessage(Feature.PatchJobs), statusCode: StatusCodes.Status403Forbidden),
        // Aufräumen entfernt Pakete: derselbe Schalter wie beim Patchen.
        JobType.Cleanup when !features.IsOn(Feature.PatchJobs) => Results.Problem(FeatureFlags.DisabledMessage(Feature.PatchJobs), statusCode: StatusCodes.Status403Forbidden),
        JobType.Reboot when !features.IsOn(Feature.Reboots) => Results.Problem(FeatureFlags.DisabledMessage(Feature.Reboots), statusCode: StatusCodes.Status403Forbidden),
        _ => null,
    };

    /// <summary>Aufräumen gibt es nur auf apt-Hosts, deren Agent die Aktion meldet; sonst bliebe der Auftrag liegen.</summary>
    private static async Task<IResult?> CheckCleanupAsync(JobType type, Guid hostId, AppDbContext db, CancellationToken ct)
    {
        if (type != JobType.Cleanup)
        {
            return null;
        }

        var host = await db.Hosts.AsNoTracking().SingleOrDefaultAsync(h => h.Id == hostId, ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        return ModuleJson.Supports(host, AgentModules.Updates, ModuleActions.Cleanup)
            ? null
            : Results.Problem(L.T("Dieser Host kann nicht aufräumen: Es gibt es nur mit apt (Debian, Ubuntu), und der Agent muss die Aktion kennen – er aktualisiert sich gleich selbst.",
                "This host cannot clean up: it only exists with apt (Debian, Ubuntu), and the agent has to know the action - it will update itself shortly."),
                statusCode: StatusCodes.Status409Conflict);
    }

    private static async Task<IResult> CreateJob(Guid hostId, CreateJobRequest request, ClaimsPrincipal user, AppDbContext db, AuditLog audit, FeatureFlags features, CancellationToken ct)
    {
        if (CheckFeature(request.Type, features) is { } disabled)
        {
            return disabled;
        }

        if (request.Type is not (JobType.Scan or JobType.Patch or JobType.Reboot or JobType.Cleanup))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["type"] = [L.T("Programm-Updates über /app-updates starten.", "Start program updates via /app-updates.")] });
        }

        if (await CheckCleanupAsync(request.Type, hostId, db, ct) is { } cannotClean)
        {
            return cannotClean;
        }

        var plan = await JobPlanner.PlanAsync(db, [hostId], request.Type, request.Scope, request.AllowReboot, $"admin:{user.Identity!.Name}", ct, request.RemoveOldKernels);
        if (plan.Skipped.Count > 0)
        {
            var skip = plan.Skipped[0];
            return skip.Reason == JobPlanner.HostNotFound
                ? Results.NotFound()
                : Results.Problem(skip.Reason, statusCode: StatusCodes.Status409Conflict);
        }

        var job = plan.Created[0];
        audit.Add("job.created", $"{job.Type} ({job.Scope}, reboot {(job.AllowReboot ? "allowed" : "no")}{(job.RemoveOldKernels ? ", remove old kernels" : "")}) for {job.Host!.Name}", siteId: job.Host.SiteId, hostId: job.HostId);
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Created($"/api/jobs/{job.Id}", await Project(db.Jobs.Where(j => j.Id == job.Id)).SingleAsync(ct));
    }

    public sealed record BulkJobRequest(Guid[] HostIds, JobType Type, PatchScope Scope = PatchScope.Security, bool AllowReboot = false, bool RemoveOldKernels = false);

    public sealed record BulkJobResult(int Created, IReadOnlyList<JobPlanner.Skip> Skipped);

    private static async Task<IResult> CreateJobsBulk(BulkJobRequest request, ClaimsPrincipal user, AppDbContext db, AuditLog audit, FeatureFlags features, CancellationToken ct)
    {
        if (CheckFeature(request.Type, features) is { } disabled)
        {
            return disabled;
        }

        if (request.HostIds is null || request.HostIds.Length == 0 || request.HostIds.Length > JobPlanner.MaxHostsPerRequest)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["hostIds"] = [L.T($"1 bis {JobPlanner.MaxHostsPerRequest} Hosts auswählen.", $"Select 1 to {JobPlanner.MaxHostsPerRequest} hosts.")] });
        }

        if (request.Type is not (JobType.Scan or JobType.Patch or JobType.Reboot))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["type"] = [L.T("Programm-Updates über /app-updates starten.", "Start program updates via /app-updates.")] });
        }

        var plan = await JobPlanner.PlanAsync(db, request.HostIds, request.Type, request.Scope, request.AllowReboot, $"admin:{user.Identity!.Name}", ct, request.RemoveOldKernels);
        foreach (var job in plan.Created)
        {
            audit.Add("job.created", $"{job.Type} ({job.Scope}, reboot {(job.AllowReboot ? "allowed" : "no")}{(job.RemoveOldKernels ? ", remove old kernels" : "")}) for {job.Host!.Name} (bulk)", siteId: job.Host.SiteId, hostId: job.HostId);
        }

        // Auf einem Host kam inzwischen etwas dazwischen: nichts anlegen, erneuter Versuch überspringt ihn dann
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new BulkJobResult(plan.Created.Count, plan.Skipped));
    }

    private static async Task<IResult> ListJobs(Guid? hostId, Guid? siteId, int? limit, AppDbContext db, CancellationToken ct)
    {
        var query = db.Jobs.AsQueryable();
        if (hostId is not null)
        {
            query = query.Where(j => j.HostId == hostId);
        }

        if (siteId is not null)
        {
            query = query.Where(j => j.Host!.SiteId == siteId);
        }

        // Obergrenze 2000: so weit kommt „mehr laden“ in der Jobliste.
        return Results.Ok(await Project(query.OrderByDescending(j => j.CreatedAt).Take(Math.Clamp(limit ?? 50, 1, 2000))).ToListAsync(ct));
    }

    /// <summary>Mit afterId nur neue Logzeilen (für das Live-Log im Dashboard).</summary>
    private static async Task<IResult> GetJob(Guid id, long? afterId, AppDbContext db, CancellationToken ct)
    {
        var job = await Project(db.Jobs.Where(j => j.Id == id)).SingleOrDefaultAsync(ct);
        if (job is null)
        {
            return Results.NotFound();
        }

        var after = afterId ?? 0;
        var lines = await db.JobLogEntries
            .Where(l => l.JobId == id && l.Id > after)
            .OrderBy(l => l.Id)
            .Take(5000)
            .Select(l => new JobLogLineDto(l.Id, l.Timestamp, l.Text))
            .ToListAsync(ct);

        return Results.Ok(new JobDetailDto(job, lines, await AheadAsync(db, job, ct)));
    }

    /// <summary>
    /// Gescheiterten Job abhaken: Er verschwindet aus „Was dich braucht", bleibt aber mit Log und Ergebnis in der
    /// Historie. Für alles, was man gesehen und entschieden hat – sonst mahnt die Startseite ewig dieselben Jobs an.
    /// </summary>
    private static async Task<IResult> AcknowledgeJob(Guid id, ClaimsPrincipal user, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var job = await db.Jobs.Include(j => j.Host).SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return Results.NotFound();
        }

        if (job.Status is not (JobStatus.Failed or JobStatus.Rejected))
        {
            return Results.Problem(L.T("Nur gescheiterte Jobs lassen sich abhaken.", "Only failed jobs can be marked as seen."), statusCode: StatusCodes.Status409Conflict);
        }

        if (job.AcknowledgedAt is null)
        {
            job.AcknowledgedAt = DateTime.UtcNow;
            job.AcknowledgedBy = $"admin:{user.Identity?.Name}";
            audit.Add("job.acknowledged", $"{job.Type} for {job.Host!.Name}", siteId: job.Host.SiteId, hostId: job.HostId);
            await db.SaveChangesAsync(ct);
        }

        return Results.NoContent();
    }

    /// <summary>Doch wieder offen: Der Job zählt wieder mit (ein Haken aus Versehen ist so kein Verlust).</summary>
    private static async Task<IResult> UnacknowledgeJob(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var job = await db.Jobs.Include(j => j.Host).SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return Results.NotFound();
        }

        if (job.AcknowledgedAt is not null)
        {
            job.AcknowledgedAt = null;
            job.AcknowledgedBy = null;
            audit.Add("job.unacknowledged", $"{job.Type} for {job.Host!.Name}", siteId: job.Host.SiteId, hostId: job.HostId);
            await db.SaveChangesAsync(ct);
        }

        return Results.NoContent();
    }

    public sealed record AcknowledgedDto(int Count);

    /// <summary>
    /// Alle gescheiterten Jobs des Zeitraums abhaken, den die Startseite anmahnt (optional nur einer Site). Genau
    /// das, was der Knopf „Alle als gesehen markieren" dort tut.
    /// </summary>
    private static async Task<IResult> AcknowledgeFailed(Guid? siteId, ClaimsPrincipal user, AppDbContext db, AuditLog audit, CancellationToken ct) =>
        Results.Ok(new AcknowledgedDto(await AcknowledgeFailedAsync(db, siteId, $"admin:{user.Identity?.Name}", DateTime.UtcNow, audit, ct)));

    /// <summary>Kern von „Alle als gesehen markieren“; Rückgabe: wie viele Jobs abgehakt wurden. (Öffentlich für Tests.)</summary>
    public static async Task<int> AcknowledgeFailedAsync(AppDbContext db, Guid? siteId, string actor, DateTime now, AuditLog? audit, CancellationToken ct)
    {
        var since = now - HostEndpoints.FailedJobsWindow;
        var jobs = await db.Jobs.Include(j => j.Host)
            .Where(j => (j.Status == JobStatus.Failed || j.Status == JobStatus.Rejected) && j.FinishedAt >= since && j.AcknowledgedAt == null
                        && (siteId == null || j.Host!.SiteId == siteId))
            .ToListAsync(ct);
        foreach (var job in jobs)
        {
            job.AcknowledgedAt = now;
            job.AcknowledgedBy = actor;
        }

        if (jobs.Count > 0)
        {
            audit?.Add("job.acknowledged", $"{jobs.Count} failed job(s) of the last {(int)HostEndpoints.FailedJobsWindow.TotalDays} days", siteId: siteId);
            await db.SaveChangesAsync(ct);
        }

        return jobs.Count;
    }

    private static async Task<IResult> CancelJob(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var job = await db.Jobs.Include(j => j.Host).SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job is null)
        {
            return Results.NotFound();
        }

        // Laufende Jobs lassen sich nicht abbrechen: ein halb fertiges apt/dpkg ist schlimmer als ein fertiges.
        // Geprüft wird beim Schreiben: Holt der Agent den Job gerade ab, gewinnt genau einer von beiden.
        if (!await JobPlanner.TryWithdrawAsync(db, job.Id, null, DateTime.UtcNow, ct))
        {
            return Results.Problem(L.T("Nur geplante Jobs können abgebrochen werden.", "Only queued jobs can be cancelled."),statusCode: StatusCodes.Status409Conflict);
        }

        // Compose-Datei (kann Passwörter enthalten) nicht im abgebrochenen Job liegen lassen
        ContainerManagementEndpoints.TakeRequest(job);
        audit.Add("job.cancelled", $"{job.Type} for {job.Host!.Name}", siteId: job.Host.SiteId, hostId: job.HostId);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
