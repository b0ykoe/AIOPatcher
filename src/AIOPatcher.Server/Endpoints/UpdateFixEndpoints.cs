using System.Security.Claims;
using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

/// <summary>
/// Von Hand nachhelfen, wenn Windows ein Update nicht installiert bekommt (z. B. 0x800F0991): ein einzelnes Paket aus
/// dem Microsoft Update Catalog installieren oder den Komponentenspeicher reparieren. Jeweils ein Job mit Live-Log.
/// Nur Admins, nur mit Funktionsschalter <see cref="Feature.UpdateFixes"/>; der Host muss es zusätzlich in seiner
/// policy.json erlauben (allowUpdateFixes – das setzt nur jemand auf dem Host selbst).
/// </summary>
public static partial class UpdateFixEndpoints
{
    /// <param name="Url">Download-Link aus dem Update-Katalog (der Server holt die Datei).</param>
    /// <param name="Kb">KB-Nummer, falls bekannt (nur für Job und Log).</param>
    public sealed record PackageFromUrlRequest(string Url, string? Kb = null);

    public static void MapUpdateFixEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/hosts/{id:guid}").RequireAuthorization(UserAccounts.AdminPolicy);
        admin.MapPost("/update-package", FromUrlAsync);
        admin.MapPost("/update-package/file", FromFileAsync);
        admin.MapPost("/update-repair", RepairAsync);
    }

    /// <summary>Paket eines Jobs (Payload); null, wenn der Job keins trägt.</summary>
    public static UpdatePackageRequest? PackageOf(PatchJob job)
    {
        if (job.Type != JobType.UpdatePackage || job.Payload is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(json, PullJsonContext.Default.UpdatePackageRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Warum es für diesen Host nicht geht (Schalter, Betriebssystem, Agent, gemeldete Policy); null = geht.</summary>
    public static string? Blocked(ManagedHost host, bool featureOn, string action)
    {
        if (!featureOn)
        {
            return FeatureFlags.DisabledMessage(Feature.UpdateFixes);
        }

        if (host.OsFamily != OsFamily.Windows)
        {
            return L.T("Das gibt es nur für Windows-Hosts.", "This only exists for Windows hosts.");
        }

        if (!ModuleJson.Supports(host, AgentModules.Updates, action))
        {
            return L.T("Der Agent auf diesem Host kann das noch nicht; er aktualisiert sich gleich selbst.",
                "The agent on this host cannot do this yet; it will update itself shortly.");
        }

        if (PolicyReport.Parse(host.ReportedPolicy)?.AllowUpdateFixes == false)
        {
            return L.T("Auf dem Host nicht freigegeben. Dort einmal ausführen: aiopatcher-agent policy set allowUpdateFixes true",
                "Not allowed on the host. Run there once: aiopatcher-agent policy set allowUpdateFixes true");
        }

        return null;
    }

    private static async Task<IResult> FromUrlAsync(Guid id, PackageFromUrlRequest request, ClaimsPrincipal user, AppDbContext db, AuditLog audit,
        FeatureFlags features, UpdatePackages packages, CancellationToken ct)
    {
        if (await PrepareAsync(id, db, features, ModuleActions.Package, ct) is { } problem)
        {
            return problem;
        }

        if (UpdatePackages.CheckUrl(request.Url) is { } invalid)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["url"] = [invalid] });
        }

        StoredPackage stored;
        try
        {
            stored = await packages.DownloadAsync(request.Url, ct);
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }

        return await QueueAsync(id, stored, request.Kb, user, db, audit, ct);
    }

    /// <summary>
    /// Paket als Rohdaten im Rumpf (die Datei, die jemand im Update-Katalog heruntergeladen hat). Kein Formular:
    /// So läuft die Datei direkt auf die Platte, ohne Zwischenspeicher im Speicher.
    /// </summary>
    private static async Task<IResult> FromFileAsync(Guid id, string name, string? kb, HttpContext http, ClaimsPrincipal user, AppDbContext db, AuditLog audit,
        FeatureFlags features, UpdatePackages packages, CancellationToken ct)
    {
        if (await PrepareAsync(id, db, features, ModuleActions.Package, ct) is { } problem)
        {
            return problem;
        }

        if (!UpdatePackages.IsPackageName(name))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["name"] = [L.T("Es gehen nur Dateien mit der Endung .msu oder .cab.", "Only files ending in .msu or .cab are accepted.")],
            });
        }

        // Für diesen Aufruf mehr als die üblichen 30 MB zulassen (ein Update-Paket ist größer).
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = UpdatePackages.MaxSize;
        }

        StoredPackage stored;
        try
        {
            stored = await packages.StoreAsync(http.Request.Body, name, ct);
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            return Results.Problem(L.T($"Die Datei ist größer als {UpdatePackages.MaxSize / 1024 / 1024 / 1024} GB.",
                $"The file is larger than {UpdatePackages.MaxSize / 1024 / 1024 / 1024} GB."), statusCode: StatusCodes.Status400BadRequest);
        }

        return await QueueAsync(id, stored, kb, user, db, audit, ct);
    }

    private static async Task<IResult> RepairAsync(Guid id, ClaimsPrincipal user, AppDbContext db, AuditLog audit, FeatureFlags features, CancellationToken ct)
    {
        if (await PrepareAsync(id, db, features, ModuleActions.Repair, ct) is { } problem)
        {
            return problem;
        }

        var host = (await db.Hosts.FindAsync([id], ct))!;
        var job = new PatchJob
        {
            HostId = id,
            Type = JobType.UpdateRepair,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Summary = L.T("Windows-Update reparieren (DISM, sfc)", "Repair Windows servicing (DISM, sfc)"),
        };
        db.Jobs.Add(job);
        audit.Add("update.repair", $"{host.Name}: DISM /RestoreHealth + sfc /scannow", siteId: host.SiteId, hostId: host.Id);
        return !await JobPlanner.TrySaveAsync(db, ct)
            ? Results.Problem(JobPlanner.HostBusy, statusCode: StatusCodes.Status409Conflict)
            : Results.Ok(new { job.Id });
    }

    /// <summary>Host da, Schalter an, Host erlaubt es, kein anderer Job offen; null = alles in Ordnung.</summary>
    private static async Task<IResult?> PrepareAsync(Guid id, AppDbContext db, FeatureFlags features, string action, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        var featureOn = features.IsOn(Feature.UpdateFixes);
        if (Blocked(host, featureOn, action) is { } blocked)
        {
            return Results.Problem(blocked, statusCode: featureOn ? StatusCodes.Status409Conflict : StatusCodes.Status403Forbidden);
        }

        return await db.Jobs.AnyAsync(j => j.HostId == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct)
            ? Results.Problem(L.T("Es ist bereits ein Job geplant oder aktiv.", "A job is already queued or running."), statusCode: StatusCodes.Status409Conflict)
            : null;
    }

    private static async Task<IResult> QueueAsync(Guid id, StoredPackage stored, string? kb, ClaimsPrincipal user, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = (await db.Hosts.FindAsync([id], ct))!;
        var request = new UpdatePackageRequest(stored.Sha256, stored.FileName, stored.Sha256, stored.Size, Kb(kb));
        var job = new PatchJob
        {
            HostId = id,
            Type = JobType.UpdatePackage,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Packages = stored.FileName,
            Payload = JsonSerializer.Serialize(request, PullJsonContext.Default.UpdatePackageRequest),
            Summary = L.T($"Paket installieren: {stored.FileName}", $"Install package: {stored.FileName}"),
        };
        db.Jobs.Add(job);
        audit.Add("update.package", $"{host.Name}: {stored.FileName} ({stored.Size / 1024 / 1024.0:0.0} MB, SHA-256 {stored.Sha256[..12]}…)",
            siteId: host.SiteId, hostId: host.Id);
        return !await JobPlanner.TrySaveAsync(db, ct)
            ? Results.Problem(JobPlanner.HostBusy, statusCode: StatusCodes.Status409Conflict)
            : Results.Ok(new { job.Id });
    }

    /// <summary>KB-Nummer säubern (nur fürs Log; ein Titel oder Unsinn fliegt raus).</summary>
    public static string? Kb(string? value) =>
        value is not null && System.Text.RegularExpressions.Regex.IsMatch(value.Trim(), @"^[Kk][Bb]\d{6,8}$") ? value.Trim().ToUpperInvariant() : null;
}
