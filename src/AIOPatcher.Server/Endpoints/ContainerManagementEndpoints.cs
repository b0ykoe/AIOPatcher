using System.Security.Claims;
using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

/// <summary>
/// Mini-Docker-Manager: Container starten/stoppen/löschen, Platz freigeben, Compose bearbeiten und Stacks anlegen, jeweils als
/// Job mit Live-Log (docker.manage). Nur Admins, nur mit Funktionsschalter <see cref="Feature.ContainerManagement"/>; der Host
/// muss es zusätzlich in seiner policy.json erlauben (das setzt nur jemand auf dem Host selbst, nie der Server).
/// </summary>
public static class ContainerManagementEndpoints
{
    /// <summary>Was der Containers-Reiter für die Verwaltung braucht.</summary>
    /// <param name="Allowed">policy.json allowContainerManagement laut Agent; null = nicht gemeldet (älterer Agent).</param>
    /// <param name="Disk">"docker system df" der letzten Inventur (für "Platz freigeben").</param>
    public sealed record ManagementDto(bool AgentSupports, bool? Allowed, bool? ComposeEdit, string? ComposeRoot, IReadOnlyList<DockerDiskUsage>? Disk,
        ProtectionDto? Protection = null);

    /// <summary>Was auf dem Host vor dem Löschen geschützt ist (<see cref="ContainerProtections"/>), auch wenn es gerade keinen Container dazu gibt.</summary>
    public sealed record ProtectionDto(bool Host, IReadOnlyList<string> Stacks, IReadOnlyList<string> Containers);

    /// <param name="Protect">Schutz setzen oder aufheben.</param>
    /// <param name="Host">Der ganze Server.</param>
    public sealed record ProtectRequest(bool Protect, bool Host = false, IReadOnlyList<string>? Stacks = null, IReadOnlyList<string>? Containers = null);

    /// <param name="Status">Status des Lese- bzw. Scan-Jobs; File/Scan nur einmal, danach auf dem Server gelöscht.</param>
    /// <param name="Waits">Der Job wartet noch, weil auf dem Host vorher andere dran sind.</param>
    public sealed record ComposeReadDto(JobStatus Status, string? Summary, ComposeFileResult? File, PruneScan? Scan = null, bool Waits = false);

    /// <summary>Gespeicherter Stand einer Compose-Datei für den Editor.</summary>
    /// <param name="Current">Hash gleich dem zuletzt gemeldeten (Stand der letzten Container-Meldung).</param>
    public sealed record CachedComposeDto(ComposeFileResult File, DateTime? CachedAt, bool Current, DateTime ReportedAt);

    public static void MapContainerManagementEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/hosts/{id:guid}/containers").RequireAuthorization(UserAccounts.AdminPolicy);
        admin.MapPost("/manage", ManageAsync);
        admin.MapPost("/protect", ProtectAsync);
        admin.MapGet("/compose/{jobId:guid}", ComposeAsync);
        admin.MapGet("/result/{jobId:guid}", ComposeAsync);
        admin.MapGet("/compose-cache/{project}", CachedComposeAsync);
    }

    public static ManagementDto Management(ManagedHost host, ContainerProtections? protections = null)
    {
        var policy = PolicyReport.Parse(host.ReportedPolicy);
        List<DockerDiskUsage>? disk = null;
        if (host.DockerDisk is { } json)
        {
            try
            {
                disk = JsonSerializer.Deserialize(json, PullJsonContext.Default.ListDockerDiskUsage);
            }
            catch (JsonException)
            {
            }
        }

        return new ManagementDto(ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.Manage), policy?.AllowContainerManagement, policy?.AllowComposeEdit,
            policy?.ComposeRoot, disk, protections is null ? null : new ProtectionDto(protections.HostProtected(host.Id),
                protections.Names(host.Id, ContainerProtections.Stack), protections.Names(host.Id, ContainerProtections.Container)));
    }

    /// <summary>Warum der Auftrag für diesen Host nicht geht (Schalter, Agent, gemeldete Policy); null = geht.</summary>
    public static string? Blocked(ManagedHost host, ContainerManageRequest request, bool featureOn)
    {
        if (!featureOn)
        {
            return FeatureFlags.DisabledMessage(Feature.ContainerManagement);
        }

        if (!ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.Manage))
        {
            return L.T("Der Agent auf diesem Host kann noch keine Container verwalten; er aktualisiert sich gleich selbst.",
                "The agent on this host cannot manage containers yet; it will update itself shortly.");
        }

        var policy = PolicyReport.Parse(host.ReportedPolicy);
        if (policy?.AllowContainerManagement == false)
        {
            return L.T("Auf dem Host nicht freigegeben. Dort einmal ausführen: sudo aiopatcher-agent policy set allowContainerManagement true",
                "Not allowed on the host. Run there once: sudo aiopatcher-agent policy set allowContainerManagement true");
        }

        if (ContainerOps.NeedsComposeEdit(request.Op) && policy?.AllowComposeEdit == false)
        {
            return L.T("Compose bearbeiten ist auf dem Host nicht freigegeben. Dort einmal ausführen: sudo aiopatcher-agent policy set allowComposeEdit true",
                "Editing compose files is not allowed on the host. Run there once: sudo aiopatcher-agent policy set allowComposeEdit true");
        }

        return null;
    }

    /// <summary>Kurztext für Job und Audit (ohne Datei-Inhalt).</summary>
    public static string Describe(ContainerManageRequest r)
    {
        var targets = r.Containers is { Count: > 0 } names ? string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" +{names.Count - 5}" : "") : r.Project ?? "";
        var volumes = r.Volumes ? L.T(" (mit Volumes)", " (with volumes)") : "";
        return r.Op switch
        {
            ContainerOps.Start => L.T($"Starten: {targets}", $"Start: {targets}"),
            ContainerOps.Stop => L.T($"Stoppen: {targets}", $"Stop: {targets}"),
            ContainerOps.Restart => L.T($"Neu starten: {targets}", $"Restart: {targets}"),
            ContainerOps.Remove => L.T($"Löschen: {targets}{volumes}", $"Delete: {targets}{volumes}"),
            ContainerOps.Down => L.T($"Stack entfernen (down): {targets}{volumes}", $"Take stack down: {targets}{volumes}"),
            ContainerOps.Prune => L.T($"Platz freigeben{volumes}", $"Reclaim space{volumes}"),
            ContainerOps.Scan => L.T("Prüfen, was Platz freigeben löschen würde", "Check what reclaiming space would delete"),
            ContainerOps.Clean => L.T($"Platz freigeben: {r.Images?.Count ?? 0} Images, {r.VolumeNames?.Count ?? 0} Volumes{(r.BuildCache ? ", Build-Cache" : "")}",
                $"Reclaim space: {r.Images?.Count ?? 0} images, {r.VolumeNames?.Count ?? 0} volumes{(r.BuildCache ? ", build cache" : "")}"),
            ContainerOps.ReadCompose => L.T($"Compose-Datei lesen: {targets}", $"Read compose file: {targets}"),
            ContainerOps.WriteCompose => L.T($"Compose-Datei speichern: {targets}{(r.Up ? " + up -d" : "")}", $"Save compose file: {targets}{(r.Up ? " + up -d" : "")}"),
            _ => L.T($"Neuer Stack: {targets}{(r.Up ? " + up -d" : "")}", $"New stack: {targets}{(r.Up ? " + up -d" : "")}"),
        };
    }

    public static async Task<IResult> ManageAsync(Guid id, ContainerManageRequest request, ClaimsPrincipal user, AppDbContext db, AuditLog audit,
        FeatureFlags features, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        if (ContainerOps.Invalid(request) is { } invalid)
        {
            return Results.Problem(invalid, statusCode: StatusCodes.Status400BadRequest);
        }

        if (Blocked(host, request, features.IsOn(Feature.ContainerManagement)) is { } blocked)
        {
            return Results.Problem(blocked, statusCode: features.IsOn(Feature.ContainerManagement) ? StatusCodes.Status409Conflict : StatusCodes.Status403Forbidden);
        }

        // Nur, was der Host gemeldet hat (ein neuer Stack darf es dagegen noch nicht geben)
        var known = await db.Containers.Where(c => c.HostId == id).Select(c => new { c.Name, c.ComposeProject }).ToListAsync(ct);
        if (ContainerOps.OnContainers(request.Op) && request.Containers!.FirstOrDefault(n => known.All(k => k.Name != n)) is { } unknown)
        {
            return Results.Problem(L.T($"Container {unknown} ist auf diesem Host nicht bekannt.", $"Container {unknown} is not known on this host."), statusCode: StatusCodes.Status404NotFound);
        }

        if (request.Op is ContainerOps.Down or ContainerOps.ReadCompose or ContainerOps.WriteCompose && known.All(k => k.ComposeProject != request.Project))
        {
            return Results.Problem(L.T($"Stack {request.Project} ist auf diesem Host nicht bekannt.", $"Stack {request.Project} is not known on this host."), statusCode: StatusCodes.Status404NotFound);
        }

        if (request.Op == ContainerOps.Create && known.Any(k => k.ComposeProject == request.Project))
        {
            return Results.Problem(L.T($"Einen Stack {request.Project} gibt es schon.", $"A stack {request.Project} already exists."), statusCode: StatusCodes.Status409Conflict);
        }

        var protections = await ContainerProtections.LoadAsync(db, [id], ct);
        if (protections.Refuses(id, request, known.Select(k => (k.Name, k.ComposeProject))) is { } kept)
        {
            return Results.Problem(kept, statusCode: StatusCodes.Status409Conflict);
        }

        var clean = request with
        {
            Containers = request.Containers?.Distinct().ToList(),
            KeepProjects = request.Op == ContainerOps.Clean && protections.Names(id, ContainerProtections.Stack) is { Count: > 0 } keep ? keep : null,
        };
        var job = new PatchJob
        {
            HostId = id,
            Type = JobType.ContainerManage,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            // Audit und Job nennen gelöschte Volumes beim Namen (Daten), Images nur als Anzahl
            Packages = AgentEndpoints.Truncate(clean.Containers is { Count: > 0 } names ? string.Join(',', names)
                : clean.Op == ContainerOps.Clean ? $"images:{clean.Images?.Count ?? 0};volumes:{string.Join(',', clean.VolumeNames ?? [])}{(clean.BuildCache ? ";buildcache" : "")}"
                : clean.Project ?? "", 4000),
            Payload = JsonSerializer.Serialize(clean, PullJsonContext.Default.ContainerManageRequest),
            Summary = Describe(clean),
        };
        // Lesen ändert nichts: Wer den Dialog schließt und wieder öffnet, bekommt den Job, den er schon angefordert hat
        if (clean.Op is ContainerOps.ReadCompose or ContainerOps.Scan && await SameRequestAsync(db, job, ct) is { } asked)
        {
            return Results.Ok(new { Id = asked });
        }

        db.Jobs.Add(job);
        // Audit ohne Datei-Inhalt
        audit.Add("container.manage", $"{host.Name}: {clean.Op} {job.Packages}{(clean.Volumes ? " volumes" : "")}{(clean.Up ? " up" : "")}", siteId: host.SiteId, hostId: host.Id);
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new { job.Id });
    }

    /// <summary>
    /// Schutz vor dem Löschen setzen oder aufheben. Braucht weder den Schalter noch die Freigabe auf dem Host: Er nimmt Dinge auch
    /// aus "Aufräumen" heraus, und wer das Löschen später erlaubt, hat dann schon vorgesorgt.
    /// </summary>
    public static async Task<IResult> ProtectAsync(Guid id, ProtectRequest request, ClaimsPrincipal user, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        var stacks = (request.Stacks ?? []).Distinct().ToList();
        var containers = (request.Containers ?? []).Distinct().ToList();
        if ((!request.Host && stacks.Count == 0 && containers.Count == 0) || stacks.Count > ContainerProtections.MaxNames || containers.Count > ContainerProtections.MaxNames)
        {
            return Results.Problem(L.T($"1 bis {ContainerProtections.MaxNames} Stacks oder Container angeben.", $"Give 1 to {ContainerProtections.MaxNames} stacks or containers."),
                statusCode: StatusCodes.Status400BadRequest);
        }

        var known = await db.Containers.Where(c => c.HostId == id).Select(c => new { c.Name, c.ComposeProject }).ToListAsync(ct);
        var unknown = !request.Protect ? null // aufheben geht auch, wenn der Stack schon weg ist
            : stacks.FirstOrDefault(s => known.All(k => k.ComposeProject != s)) ?? containers.FirstOrDefault(c => known.All(k => k.Name != c));
        if (unknown is not null)
        {
            return Results.Problem(L.T($"{unknown} ist auf diesem Host nicht bekannt.", $"{unknown} is not known on this host."), statusCode: StatusCodes.Status404NotFound);
        }

        var wanted = stacks.Select(s => (Scope: ContainerProtections.Stack, Name: s)).Concat(containers.Select(c => (Scope: ContainerProtections.Container, Name: c))).ToList();
        if (request.Host)
        {
            wanted.Add((ContainerProtections.Host, ""));
        }

        var existing = await db.ContainerProtections.Where(p => p.HostId == id).ToListAsync(ct);
        var changed = wanted.Where(w => existing.Any(e => e.Scope == w.Scope && e.Name == w.Name) != request.Protect).ToList();
        if (changed.Count == 0)
        {
            return Results.NoContent();
        }

        if (request.Protect)
        {
            db.ContainerProtections.AddRange(changed.Select(w => new ContainerProtection
            {
                HostId = id, Scope = w.Scope, Name = w.Name, CreatedBy = user.Identity?.Name ?? "admin", CreatedAt = DateTime.UtcNow,
            }));
        }
        else
        {
            db.ContainerProtections.RemoveRange(existing.Where(e => changed.Contains((e.Scope, e.Name))));
        }

        audit.Add(request.Protect ? "container.protect" : "container.unprotect",
            $"{host.Name}: {AgentEndpoints.Truncate(string.Join(", ", changed.Select(w => w.Scope == ContainerProtections.Host ? "whole server" : $"{w.Scope} {w.Name}")), 2000)}",
            siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>
    /// Der Schutz kam, als der Löschauftrag schon wartete: Er geht dann nicht mehr an den Agent. null = darf laufen.
    /// </summary>
    public static async Task<string?> RefusedByProtectionAsync(AppDbContext db, PatchJob job, CancellationToken ct)
    {
        if (job.Type != JobType.ContainerManage || string.IsNullOrEmpty(job.Payload))
        {
            return null;
        }

        try
        {
            if (JsonSerializer.Deserialize(job.Payload, PullJsonContext.Default.ContainerManageRequest) is not { } request)
            {
                return null;
            }

            var known = await db.Containers.Where(c => c.HostId == job.HostId).Select(c => new { c.Name, c.ComposeProject }).ToListAsync(ct);
            return (await ContainerProtections.LoadAsync(db, [job.HostId], ct)).Refuses(job.HostId, request, known.Select(k => (k.Name, k.ComposeProject)));
        }
        catch (JsonException)
        {
            return null; // der Agent lehnt einen kaputten Auftrag selbst ab
        }
    }

    /// <summary>Derselbe Auftrag desselben Bedieners, der auf dem Host noch offen ist; null = keiner.</summary>
    public static Task<Guid?> SameRequestAsync(AppDbContext db, PatchJob job, CancellationToken ct) =>
        db.Jobs.Where(j => j.HostId == job.HostId && j.Type == job.Type && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)
                && j.Payload == job.Payload && j.RequestedBy == job.RequestedBy)
            .Select(j => (Guid?)j.Id).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Gespeicherter Stand einer Compose-Datei (sofort, ohne auf den Agent zu warten). Nur mit Schalter und solange der Host
    /// Compose erlaubt; sonst 404 und der Vorrat des Hosts wird gelöscht.
    /// </summary>
    private static async Task<IResult> CachedComposeAsync(Guid id, string project, AppDbContext db, FeatureFlags features,
        Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null || !ContainerOps.IsValidProjectName(project))
        {
            return Results.NotFound();
        }

        var policy = PolicyReport.Parse(host.ReportedPolicy);
        if (!features.IsOn(Feature.ContainerManagement) || policy?.AllowContainerManagement != true || policy.AllowComposeEdit != true)
        {
            await ComposeCache.ForgetAsync(db, host.Id, ct);
            await db.SaveChangesAsync(ct);
            return Results.NotFound();
        }

        return await ComposeCache.ReadAsync(db, id, project, ComposeCache.Protector(protection), ct) is { } cached
            ? Results.Ok(new CachedComposeDto(cached.File, cached.Entry.CachedAt, cached.Entry.Sha256 == cached.Entry.ReportedSha256, cached.Entry.ReportedAt))
            : Results.NotFound();
    }

    /// <summary>Ergebnis eines Lese-Jobs; den Inhalt gibt es genau einmal (danach gelöscht, er kann Passwörter enthalten).</summary>
    private static async Task<IResult> ComposeAsync(Guid id, Guid jobId, AppDbContext db, CancellationToken ct)
    {
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId && j.HostId == id && j.Type == JobType.ContainerManage, ct);
        if (job is null)
        {
            return Results.NotFound();
        }

        ComposeFileResult? file = null;
        PruneScan? scan = null;
        if (job.Result is { } json)
        {
            try
            {
                // Welche Art Ergebnis, sagt der Auftrag (Scan für "Platz freigeben" oder gelesene Compose-Datei)
                var op = job.Payload is null ? null : JsonSerializer.Deserialize(job.Payload, PullJsonContext.Default.ContainerManageRequest)?.Op;
                if (op == ContainerOps.Scan)
                {
                    scan = JsonSerializer.Deserialize(json, PullJsonContext.Default.PruneScan);
                }
                else
                {
                    file = JsonSerializer.Deserialize(json, PullJsonContext.Default.ComposeFileResult);
                }
            }
            catch (JsonException)
            {
            }

            job.Result = null;
            await db.SaveChangesAsync(ct);
        }

        var waits = job.Status == JobStatus.Queued
            && await db.Jobs.AnyAsync(o => o.HostId == id && (o.Status == JobStatus.Running || o.Status == JobStatus.Queued && o.CreatedAt < job.CreatedAt), ct);
        return Results.Ok(new ComposeReadDto(job.Status, job.Summary, file, scan, waits));
    }

    /// <summary>
    /// Auftrag eines Jobs für den Agent; der Inhalt einer Compose-Datei verschwindet dabei aus dem Job (er steht danach nur
    /// noch auf dem Host). null bei kaputtem Payload.
    /// </summary>
    public static ContainerManageRequest? TakeRequest(PatchJob job)
    {
        if (job.Type != JobType.ContainerManage || string.IsNullOrEmpty(job.Payload))
        {
            return null;
        }

        try
        {
            var request = JsonSerializer.Deserialize(job.Payload, PullJsonContext.Default.ContainerManageRequest);
            if (request?.Content is not null)
            {
                job.Payload = JsonSerializer.Serialize(request with { Content = null }, PullJsonContext.Default.ContainerManageRequest);
            }

            return request;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
