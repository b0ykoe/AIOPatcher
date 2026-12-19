using System.Security.Claims;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

/// <summary>Dashboard-API für Abläufe (Vorlagen) und Läufe (Ausführungen).</summary>
public static class RunbookEndpoints
{
    public const int MaxWaves = 20;

    public sealed record WaveHostDto(Guid Id, string Name, string SiteName);

    /// <summary>Hosts = ausgewählte; Members = effektiv (ausgewählt, per Regel, "alle übrigen"), so wie ein Lauf sie jetzt nähme.</summary>
    public sealed record RunbookWaveDto(Guid Id, int Order, string Name, PatchScope Scope, bool AllowReboot, bool RequireApproval, IReadOnlyList<WaveHostDto> Hosts,
        bool SnapshotBeforePatch, int? RequireBackupWithinHours, int? PauseAfterMinutes = null, string? MemberTags = null, Guid? MemberSiteId = null,
        bool IncludeOthers = false, IReadOnlyList<WaveMemberDto>? Members = null, bool RemoveOldKernels = false,
        string? ContainerInclude = null, string? ContainerExclude = null, bool RunAppScripts = false, bool IncludePortainerStacks = false);

    public sealed record WaveMemberDto(Guid Id, string Name, string SiteName, PlanVia Via);

    public sealed record ScheduleDto(bool Enabled, int Days, TimeOnly Start, int DurationMinutes, DateTime? NextWindowStart, DateTime? NextWindowEnd, DateTime? LastWindowStart, string? LastWindowNote);

    public sealed record RunSummaryDto(
        Guid Id,
        Guid RunbookId,
        string RunbookName,
        RunStatus Status,
        string RequestedBy,
        DateTime CreatedAt,
        DateTime? FinishedAt,
        string? Message,
        int Total,
        int Succeeded,
        int Failed,
        int Skipped,
        int CurrentWave,
        string? CurrentWaveName,
        DateTime? NotAfter,
        DateTime? ResumeAt = null,
        PlanTarget Target = PlanTarget.System,
        string? TriggerReason = null);

    /// <summary>
    /// Läufe, die auf einen Menschen warten. Steckt in der Übersicht, damit eine Freigabe überall auffällt und nicht nur
    /// dann, wenn jemand in Auto-Patch nachsieht.
    /// </summary>
    /// <param name="WaitingApproval">Läufe, die vor einer Gruppe auf die Freigabe warten.</param>
    /// <param name="Paused">Läufe, die nach einem Fehler angehalten sind.</param>
    /// <param name="RunId">Der älteste davon (Freigaben zuerst), für den Verweis und den Knopf.</param>
    public sealed record RunAttentionDto(int WaitingApproval, int Paused, Guid? RunId, string? PlanName, string? WaveName);

    public sealed record RunbookDto(
        Guid Id,
        string Name,
        string? Description,
        RunbookFailurePolicy FailurePolicy,
        ScheduleDto Schedule,
        IReadOnlyList<RunbookWaveDto> Waves,
        RunSummaryDto? LastRun,
        PlanTarget Target = PlanTarget.System,
        ReactionDto? Reaction = null);

    /// <summary>Auslöser eines reaktiven Plans; null bei Plänen nach Zeitplan.</summary>
    /// <param name="Enabled">Scharf; aus = startet nur von Hand.</param>
    /// <param name="WaitingHosts">Hosts mit Ereignissen, für die noch kein Lauf gestartet ist (warum, steht in LastWindowNote).</param>
    public sealed record ReactionDto(bool Enabled, IReadOnlyList<PlanTrigger> Triggers, int DelayHours, int CooldownHours, bool IgnoreFreezes,
        int WaitingHosts = 0, string? WaitingReason = null);

    /// <param name="Stacks">Portainer-Stacks, die der Lauf auf diesem Host neu ausrollt; null = keine.</param>
    public sealed record RunItemDto(long Id, Guid? HostId, string HostName, RunItemStatus Status, Guid? JobId, string? Message, DateTime? StartedAt, DateTime? FinishedAt,
        IReadOnlyList<RunStackDto>? Stacks = null);

    public sealed record RunStackDto(Guid Id, string Name, JobStatus Status, string? Log);

    public sealed record RunWaveDto(int Order, string Name, PatchScope Scope, bool AllowReboot, bool RequireApproval, bool Approved, IReadOnlyList<RunItemDto> Items,
        bool SnapshotBeforePatch, int? RequireBackupWithinHours, int? PauseAfterMinutes = null, bool RemoveOldKernels = false,
        string? ContainerInclude = null, string? ContainerExclude = null, bool RunAppScripts = false, bool IncludePortainerStacks = false);

    public sealed record RunDetailDto(RunSummaryDto Run, IReadOnlyList<RunWaveDto> Waves);

    public sealed record WaveRequest(string Name, PatchScope Scope, bool AllowReboot, bool RequireApproval, List<Guid> HostIds,
        bool SnapshotBeforePatch = false, int? RequireBackupWithinHours = null, int? PauseAfterMinutes = null, string? MemberTags = null,
        Guid? MemberSiteId = null, bool IncludeOthers = false, bool RemoveOldKernels = false, string? ContainerInclude = null, string? ContainerExclude = null,
        bool RunAppScripts = false, bool IncludePortainerStacks = false);

    /// <param name="ScheduleEnabled">Reaktiv: nur in diesem Zeitfenster starten; aus = jederzeit.</param>
    /// <param name="TriggersEnabled">Reaktiv: Auslöser scharf schalten.</param>
    /// <param name="TriggerExisting">Auch für das starten, was beim Speichern schon zutrifft; sonst zählt nur Neues.</param>
    public sealed record RunbookRequest(
        string Name,
        string? Description,
        RunbookFailurePolicy FailurePolicy,
        bool ScheduleEnabled,
        int ScheduleDays,
        string ScheduleStart,
        int ScheduleDurationMinutes,
        List<WaveRequest> Waves,
        PlanTarget Target = PlanTarget.System,
        bool Reactive = false,
        bool TriggersEnabled = false,
        List<PlanTrigger>? Triggers = null,
        int TriggerDelayHours = 0,
        int TriggerCooldownHours = 12,
        bool IgnoreFreezes = false,
        bool TriggerExisting = false);

    /// <summary>Was die Auslöser eines (noch ungespeicherten) Plans jetzt schon treffen.</summary>
    public sealed record TriggerPreviewDto(IReadOnlyList<TriggerPreviewHostDto> Hosts);

    public sealed record TriggerPreviewHostDto(Guid Id, string Name, IReadOnlyList<string> Details);

    public static void MapRunbookEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        var op = api.MapGroup("").RequireAuthorization(UserAccounts.OperatorPolicy);
        api.MapGet("/runbooks", ListRunbooks);
        api.MapGet("/runbooks/{id:guid}", GetRunbook);
        op.MapPost("/runbooks", CreateRunbook);
        op.MapPut("/runbooks/{id:guid}", UpdateRunbook);
        op.MapDelete("/runbooks/{id:guid}", DeleteRunbook);
        op.MapPost("/runbooks/{id:guid}/runs", StartRun);
        op.MapPost("/runbooks/trigger-preview", PreviewTriggers);

        api.MapGet("/runbook-runs", ListRuns);
        api.MapGet("/runbook-runs/{id:guid}", GetRun);
        op.MapPost("/runbook-runs/{id:guid}/continue", (Guid id, AppDbContext db, AuditLog audit, CancellationToken ct) => Control(id, "continue", db, audit, ct));
        op.MapPost("/runbook-runs/{id:guid}/approve", (Guid id, AppDbContext db, AuditLog audit, CancellationToken ct) => Control(id, "approve", db, audit, ct));
        op.MapPost("/runbook-runs/{id:guid}/cancel", (Guid id, AppDbContext db, AuditLog audit, CancellationToken ct) => Control(id, "cancel", db, audit, ct));
    }

    // --- Abläufe --------------------------------------------------------------------------------------

    private static IQueryable<Runbook> WithDetails(AppDbContext db) =>
        db.Runbooks
            .Include(r => r.Waves).ThenInclude(w => w.Hosts).ThenInclude(h => h.Host).ThenInclude(h => h!.Site)
            .AsSplitQuery();

    private static async Task<IResult> ListRunbooks(Guid? siteId, AppDbContext db, ServerClock clock, CancellationToken ct)
    {
        var runbooks = await WithDetails(db).OrderBy(r => r.Name).ToListAsync(ct);
        var lastRuns = await LastRunsAsync(db, ct);
        var members = await MembersAsync(db, ct);
        if (siteId is { } site)
        {
            var hostSites = await db.Hosts.AsNoTracking().Where(h => !h.IsRevoked).ToDictionaryAsync(h => h.Id, h => h.SiteId, ct);
            runbooks = runbooks.Where(r => TouchesSite(r, site, members.Of(r.Id), hostSites)).ToList();
        }

        return Results.Ok(runbooks.Select(r => ToDto(r, lastRuns.GetValueOrDefault(r.Id), clock, members)));
    }

    /// <summary>
    /// Für die Site-Auswahl: der Plan patcht mindestens einen Host der Site, hat eine Gruppe für diese Site oder hat noch gar
    /// keine Mitglieder (sonst verschwände ein frisch angelegter Plan).
    /// </summary>
    public static bool TouchesSite(Runbook plan, Guid siteId, IReadOnlyDictionary<Guid, PlanMembership> membership, IReadOnlyDictionary<Guid, Guid> hostSites)
    {
        var hosts = membership.Where(m => m.Value.PlanId == plan.Id).Select(m => m.Key).ToList();
        return hosts.Count == 0
            || plan.Waves.Any(w => w.MemberSiteId == siteId)
            || hosts.Any(h => hostSites.TryGetValue(h, out var s) && s == siteId);
    }

    private static async Task<IResult> GetRunbook(Guid id, AppDbContext db, ServerClock clock, CancellationToken ct)
    {
        var runbook = await WithDetails(db).SingleOrDefaultAsync(r => r.Id == id, ct);
        if (runbook is null)
        {
            return Results.NotFound();
        }

        var lastRuns = await LastRunsAsync(db, ct);
        return Results.Ok(ToDto(runbook, lastRuns.GetValueOrDefault(runbook.Id), clock, await MembersAsync(db, ct)));
    }

    // Anlegen und Ändern unter der Sperre der Engine: Sonst löst ein Takt für etwas aus, das gerade als bekannt abgelegt wird
    public static Task<IResult> CreateRunbook(RunbookRequest request, AppDbContext db, ServerClock clock, AuditLog audit, CancellationToken ct) =>
        RunbookEngine.ExclusiveAsync<IResult>(async () =>
        {
            var runbook = new Runbook { Name = "" };
            if (await ApplyAsync(runbook, request, db, ct) is { } problem)
            {
                return problem;
            }

            db.Runbooks.Add(runbook);
            await ReactivePlans.ArmAsync(db, runbook, request.TriggerExisting, DateTime.UtcNow, ct);
            audit.Add("runbook.created", runbook.Name);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/runbooks/{runbook.Id}", ToDto(await WithDetails(db).SingleAsync(r => r.Id == runbook.Id, ct), null, clock, await MembersAsync(db, ct)));
        }, ct);

    public static Task<IResult> UpdateRunbook(Guid id, RunbookRequest request, AppDbContext db, ServerClock clock, AuditLog audit, CancellationToken ct) =>
        RunbookEngine.ExclusiveAsync<IResult>(async () =>
        {
            var runbook = await db.Runbooks.Include(r => r.Waves).ThenInclude(w => w.Hosts).SingleOrDefaultAsync(r => r.Id == id, ct);
            if (runbook is null)
            {
                return Results.NotFound();
            }

            if (await ApplyAsync(runbook, request, db, ct) is { } problem)
            {
                return problem;
            }

            await ReactivePlans.ArmAsync(db, runbook, request.TriggerExisting, DateTime.UtcNow, ct);
            audit.Add("runbook.updated", runbook.Name);
            await db.SaveChangesAsync(ct);
            var lastRuns = await LastRunsAsync(db, ct);
            return Results.Ok(ToDto(await WithDetails(db).SingleAsync(r => r.Id == id, ct), lastRuns.GetValueOrDefault(id), clock, await MembersAsync(db, ct)));
        }, ct);

    /// <summary>Für den Editor: Welche Hosts träfen die Auslöser jetzt schon? Speichert nichts.</summary>
    public static async Task<IResult> PreviewTriggers(RunbookRequest request, AppDbContext db, CancellationToken ct)
    {
        var waves = (request.Waves ?? []).Take(MaxWaves).ToList();
        var triggers = NormalizeTriggers(request.Triggers);
        if (ReactivePlans.Invalid(request.Target, triggers, waves.Any(w => w.AllowReboot), waves.Any(w => w.RunAppScripts)) is { } invalid)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["triggers"] = [invalid] });
        }

        var draft = new Runbook
        {
            Name = "", Target = request.Target, Reactive = true, Triggers = ReactivePlans.Serialize(triggers),
            Waves = waves.Select((w, index) => ToWave(w, index, request.Target)).ToList(),
        };
        var matches = await ReactivePlans.MatchAsync(db, draft, DateTime.UtcNow, ct);
        var ids = matches.Select(m => m.HostId).Distinct().ToList();
        var names = await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.Name, ct);
        return Results.Ok(new TriggerPreviewDto(matches.GroupBy(m => m.HostId)
            .Select(g => new TriggerPreviewHostDto(g.Key, names.GetValueOrDefault(g.Key) ?? "?", g.Select(m => m.Detail).Distinct().ToList()))
            .OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList()));
    }

    // Unter der Sperre der Engine: sonst startet der Zeitplan zwischen Prüfung und Löschen noch einen Lauf
    private static Task<IResult> DeleteRunbook(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct) =>
        RunbookEngine.ExclusiveAsync<IResult>(async () =>
        {
            var runbook = await db.Runbooks.FindAsync([id], ct);
            if (runbook is null)
            {
                return Results.NotFound();
            }

            if (await db.RunbookRuns.AnyAsync(r => r.RunbookId == id && (r.Status == RunStatus.Running || r.Status == RunStatus.WaitingApproval || r.Status == RunStatus.Paused), ct))
            {
                return Results.Problem(L.T("Der Patch-Plan hat einen aktiven Lauf. Erst abbrechen.", "The patch plan has an active run. Cancel it first."),statusCode: StatusCodes.Status409Conflict);
            }

            db.Runbooks.Remove(runbook);
            audit.Add("runbook.deleted", runbook.Name);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }, ct);

    /// <summary>Prüft die Eingabe und übernimmt sie. Wellen werden komplett ersetzt (laufende Läufe nutzen ihre eigene Kopie).</summary>
    private static async Task<IResult?> ApplyAsync(Runbook runbook, RunbookRequest request, AppDbContext db, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var name = request.Name?.Trim() ?? "";
        if (name.Length is < 1 or > 100)
        {
            errors["name"] = [L.T("Name muss 1 bis 100 Zeichen lang sein.", "Name must be 1 to 100 characters long.")];
        }
        else if (await db.Runbooks.AnyAsync(r => r.Name == name && r.Id != runbook.Id, ct))
        {
            errors["name"] = [L.T($"Patch-Plan „{name}“ existiert bereits.", $"Patch plan \"{name}\" already exists.")];
        }

        var schedule = new AutoPatchRequest(request.ScheduleEnabled, PatchScope.Security, false, request.ScheduleDays, request.ScheduleStart, request.ScheduleDurationMinutes);
        foreach (var (key, value) in AutoPatchSettings.Validate(schedule, out _))
        {
            errors["schedule" + char.ToUpperInvariant(key[0]) + key[1..]] = value;
        }

        var waves = request.Waves ?? [];
        if (waves.Count is < 1 or > MaxWaves)
        {
            errors["waves"] = [L.T($"1 bis {MaxWaves} Gruppen anlegen.", $"Create 1 to {MaxWaves} groups.")];
        }

        var allHostIds = waves.SelectMany(w => w.HostIds ?? []).ToList();
        if (allHostIds.Count != allHostIds.Distinct().Count())
        {
            errors["waves"] = [L.T("Jeder Host darf nur in einer Gruppe vorkommen.", "Each host may only appear in one group.")];
        }

        var known = (await db.Hosts.Select(h => h.Id).ToListAsync(ct)).ToHashSet();
        if (allHostIds.Any(id => !known.Contains(id)))
        {
            errors["waves"] = [L.T("Unbekannter Host in einer Gruppe.", "Unknown host in a group.")];
        }

        if (waves.Any(w => string.IsNullOrWhiteSpace(w.Name) || w.Name.Trim().Length > 100))
        {
            errors["waves"] = [L.T("Jede Gruppe braucht einen Namen (bis 100 Zeichen).", "Each group needs a name (up to 100 characters).")];
        }

        if (waves.Any(w => w.RequireBackupWithinHours is < 1 or > 24 * 31))
        {
            errors["waves"] = [L.T("Backup-Alter: 1 bis 744 Stunden.", "Backup age: 1 to 744 hours.")];
        }

        if (waves.Any(w => w.PauseAfterMinutes is < 1 or > 24 * 60))
        {
            errors["waves"] = [L.T("Pause: 1 bis 1440 Minuten.", "Pause: 1 to 1440 minutes.")];
        }

        if (waves.Count(w => w.IncludeOthers) > 1)
        {
            errors["waves"] = [L.T("„Alle übrigen Hosts“ kann nur eine Gruppe haben.", "Only one group can have \"all other hosts\".")];
        }
        else if (!request.Reactive && waves.Any(w => w.IncludeOthers)
                 && await db.RunbookWaves.Where(w => w.IncludeOthers && w.RunbookId != runbook.Id && w.Runbook!.Target == request.Target && !w.Runbook.Reactive)
                     .Select(w => w.Runbook!.Name).FirstOrDefaultAsync(ct) is { } other)
        {
            errors["waves"] = [L.T($"„Alle übrigen Hosts“ hat schon der Plan „{other}“.", $"Plan \"{other}\" already has \"all other hosts\".")];
        }

        var siteIds = waves.Where(w => w.MemberSiteId is not null).Select(w => w.MemberSiteId!.Value).Distinct().ToList();
        if (siteIds.Count > 0 && await db.Sites.CountAsync(s => siteIds.Contains(s.Id), ct) != siteIds.Count)
        {
            errors["waves"] = [L.T("Unbekannte Site in einer Gruppe.", "Unknown site in a group.")];
        }

        if (request.Target == PlanTarget.Containers && waves.Any(w => !ContainerPlans.ValidPatterns(w.ContainerInclude) || !ContainerPlans.ValidPatterns(w.ContainerExclude)))
        {
            errors["waves"] = [L.T("Zu viele oder zu lange Container-Muster in einer Gruppe.", "Too many or too long container patterns in a group.")];
        }

        var triggers = request.Reactive ? NormalizeTriggers(request.Triggers) : [];
        if (request.Reactive)
        {
            if (triggers.Count == 0)
            {
                errors["triggers"] = [L.T("Mindestens einen Auslöser wählen.", "Select at least one trigger.")];
            }
            else if (ReactivePlans.Invalid(request.Target, triggers, waves.Any(w => w.AllowReboot), waves.Any(w => w.RunAppScripts)) is { } invalid)
            {
                errors["triggers"] = [invalid];
            }

            if (request.TriggerDelayHours is < 0 or > ReactivePlans.MaxDelayHours)
            {
                errors["triggerDelayHours"] = [L.T($"Wartezeit: 0 bis {ReactivePlans.MaxDelayHours} Stunden.", $"Delay: 0 to {ReactivePlans.MaxDelayHours} hours.")];
            }

            if (request.TriggerCooldownHours is < 1 or > ReactivePlans.MaxCooldownHours)
            {
                errors["triggerCooldownHours"] = [L.T($"Abstand je Host: 1 bis {ReactivePlans.MaxCooldownHours} Stunden.", $"Interval per host: 1 to {ReactivePlans.MaxCooldownHours} hours.")];
            }
        }

        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        TimeOnly.TryParseExact(request.ScheduleStart, ["HH:mm", "HH:mm:ss"], out var start);
        runbook.Name = name;
        runbook.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
        runbook.FailurePolicy = request.FailurePolicy;
        runbook.ScheduleEnabled = request.ScheduleEnabled;
        runbook.ScheduleDays = (MaintenanceDays)request.ScheduleDays;
        runbook.ScheduleStart = start;
        runbook.ScheduleDurationMinutes = request.ScheduleDurationMinutes;
        if (runbook.Reactive != request.Reactive || (request.Reactive && !request.TriggersEnabled))
        {
            runbook.LastWindowNote = null; // gehört zur anderen Betriebsart bzw. zu Auslösern, die niemand mehr prüft
        }

        runbook.Target = request.Target;
        runbook.Reactive = request.Reactive;
        runbook.TriggersEnabled = request.Reactive && request.TriggersEnabled;
        runbook.Triggers = ReactivePlans.Serialize(triggers);
        runbook.TriggerDelayHours = request.Reactive ? request.TriggerDelayHours : 0;
        runbook.TriggerCooldownHours = request.Reactive ? request.TriggerCooldownHours : 12;
        runbook.IgnoreFreezes = request.Reactive && request.IgnoreFreezes;

        if (!request.Reactive)
        {
            // Ein Host ist je Art nur in einem geplanten Plan ausgewählt: hier ausgewählte Hosts verlassen die anderen
            var moved = await db.RunbookWaveHosts
                .Where(m => allHostIds.Contains(m.HostId) && m.Wave!.RunbookId != runbook.Id && m.Wave.Runbook!.Target == request.Target && !m.Wave.Runbook.Reactive)
                .ToListAsync(ct);
            db.RunbookWaveHosts.RemoveRange(moved);
        }

        // Bewusst ausgewählt: eine frühere Ausnahme ("aus allen Plänen genommen") ist damit aufgehoben. Nur beim normalen
        // Patch-Plan: Wer die Container eines Hosts plant, will ihn nicht nebenbei in einen Plan mit "alle übrigen" schieben.
        if (request is { Reactive: false, Target: PlanTarget.System })
        {
            foreach (var host in await db.Hosts.Where(h => allHostIds.Contains(h.Id) && h.PlanExcluded).ToListAsync(ct))
            {
                host.PlanExcluded = false;
            }
        }

        db.RunbookWaves.RemoveRange(runbook.Waves);
        runbook.Waves = waves.Select((w, index) => ToWave(w, index, request.Target)).ToList();
        // Ausdrücklich als neu hinzufügen: Die Gruppen haben ihre Id schon (Guid.NewGuid). Über einen geladenen Plan
        // entdeckt, hielte EF Core sie sonst für vorhanden und schickte UPDATE statt INSERT (FOREIGN KEY constraint failed).
        db.RunbookWaves.AddRange(runbook.Waves);
        return null;
    }

    /// <summary>Umfang, Neustart und alte Kernel gibt es bei Container-Plänen nicht, Container-Muster nur dort.</summary>
    private static RunbookWave ToWave(WaveRequest w, int index, PlanTarget target)
    {
        var containers = target == PlanTarget.Containers;
        return new RunbookWave
        {
            Order = index + 1,
            Name = (w.Name ?? "").Trim(),
            Scope = containers ? PatchScope.All : w.Scope,
            AllowReboot = !containers && w.AllowReboot,
            RemoveOldKernels = !containers && w.RemoveOldKernels,
            RequireApproval = w.RequireApproval,
            SnapshotBeforePatch = w.SnapshotBeforePatch,
            RequireBackupWithinHours = w.RequireBackupWithinHours,
            PauseAfterMinutes = w.PauseAfterMinutes,
            MemberTags = PatchRules.NormalizeTags((w.MemberTags ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)),
            MemberSiteId = w.MemberSiteId,
            IncludeOthers = w.IncludeOthers,
            ContainerInclude = containers ? ContainerPlans.NormalizePatterns(w.ContainerInclude) : null,
            ContainerExclude = containers ? ContainerPlans.NormalizePatterns(w.ContainerExclude) : null,
            RunAppScripts = containers && w.RunAppScripts,
            IncludePortainerStacks = containers && w.IncludePortainerStacks,
            Hosts = (w.HostIds ?? []).Select(id => new RunbookWaveHost { HostId = id }).ToList(),
        };
    }

    /// <summary>Werte und Muster nur dort behalten, wo der Auslöser sie kennt.</summary>
    private static List<PlanTrigger> NormalizeTriggers(List<PlanTrigger>? triggers) =>
        (triggers ?? []).OfType<PlanTrigger>()
            .Select(t => new PlanTrigger(t.Kind, ReactivePlans.Range(t.Kind) is null ? null : t.Value, t.Kind == PlanTriggerKind.Package ? t.Pattern?.Trim() : null))
            .ToList();

    private sealed record Members(Dictionary<Guid, Dictionary<Guid, PlanMembership>> ByPlan, Dictionary<Guid, (string Name, string Site)> Hosts, ILookup<Guid, RunbookTriggerHit> Waiting)
    {
        public Dictionary<Guid, PlanMembership> Of(Guid planId) => ByPlan.GetValueOrDefault(planId) ?? [];
    }

    private static async Task<Members> MembersAsync(AppDbContext db, CancellationToken ct) =>
        new(await PatchPlans.ResolveAllAsync(db, ct),
            (await db.Hosts.AsNoTracking().Where(h => !h.IsRevoked).Select(h => new { h.Id, h.Name, Site = h.Site!.Name }).ToListAsync(ct))
                .ToDictionary(h => h.Id, h => (h.Name, h.Site)),
            (await db.RunbookTriggerHits.AsNoTracking().Where(h => h.HandledAt == null && h.GoneSince == null).ToListAsync(ct)).ToLookup(h => h.RunbookId));

    private static ReactionDto? ToReaction(Runbook r, Members members)
    {
        if (!r.Reactive)
        {
            return null;
        }

        var waiting = members.Waiting[r.Id].Where(h => members.Hosts.ContainsKey(h.HostId)).ToList();
        return new ReactionDto(r.TriggersEnabled, ReactivePlans.Parse(r.Triggers), r.TriggerDelayHours, r.TriggerCooldownHours, r.IgnoreFreezes,
            waiting.Select(h => h.HostId).Distinct().Count(),
            waiting.Count == 0 ? null : ReactivePlans.Reason(waiting, h => ReactivePlans.NameOf(h, members.Hosts[h.HostId].Name)));
    }

    private static RunbookDto ToDto(Runbook r, RunSummaryDto? lastRun, ServerClock clock, Members members)
    {
        var byGroup = members.Of(r.Id).ToLookup(m => m.Value.GroupId);
        var next = r.ScheduleEnabled ? MaintenanceWindow.Next(r.ScheduleDays, r.ScheduleStart, r.ScheduleDurationMinutes, DateTime.UtcNow, clock.Zone) : null;
        return new RunbookDto(
            r.Id,
            r.Name,
            r.Description,
            r.FailurePolicy,
            new ScheduleDto(r.ScheduleEnabled, (int)r.ScheduleDays, r.ScheduleStart, r.ScheduleDurationMinutes, next?.StartUtc, next?.EndUtc, r.LastWindowStart, r.LastWindowNote),
            r.Waves.OrderBy(w => w.Order).Select(w => new RunbookWaveDto(
                w.Id, w.Order, w.Name, w.Scope, w.AllowReboot, w.RequireApproval,
                w.Hosts.Select(h => new WaveHostDto(h.HostId, h.Host?.Name ?? "?", h.Host?.Site?.Name ?? "")).OrderBy(h => h.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                w.SnapshotBeforePatch, w.RequireBackupWithinHours, w.PauseAfterMinutes, w.MemberTags, w.MemberSiteId, w.IncludeOthers,
                byGroup[w.Id].Where(m => members.Hosts.ContainsKey(m.Key))
                    .Select(m => new WaveMemberDto(m.Key, members.Hosts[m.Key].Name, members.Hosts[m.Key].Site, m.Value.Via))
                    .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList(),
                w.RemoveOldKernels, w.ContainerInclude, w.ContainerExclude, w.RunAppScripts, w.IncludePortainerStacks)).ToList(),
            lastRun,
            r.Target,
            ToReaction(r, members));
    }

    // --- Läufe ---------------------------------------------------------------------------------------

    private static IQueryable<RunSummaryDto> ProjectRuns(IQueryable<RunbookRun> runs) =>
        runs.Select(r => new RunSummaryDto(
            r.Id,
            r.RunbookId,
            r.Runbook!.Name,
            r.Status,
            r.RequestedBy,
            r.CreatedAt,
            r.FinishedAt,
            r.Message,
            r.Items.Count,
            r.Items.Count(i => i.Status == RunItemStatus.Succeeded),
            r.Items.Count(i => i.Status == RunItemStatus.Failed),
            r.Items.Count(i => i.Status == RunItemStatus.Skipped),
            r.CurrentWave,
            r.Waves.Where(w => w.Order == r.CurrentWave).Select(w => w.Name).FirstOrDefault(),
            r.NotAfter,
            r.ResumeAt,
            r.Target,
            r.TriggerReason));

    /// <summary>Zählt wartende und angehaltene Läufe; mit Site nur solche, die einen Host dieser Site betreffen.</summary>
    public static async Task<RunAttentionDto> AttentionAsync(AppDbContext db, Guid? siteId, CancellationToken ct)
    {
        var runs = await db.RunbookRuns.AsNoTracking()
            .Where(r => (r.Status == RunStatus.WaitingApproval || r.Status == RunStatus.Paused)
                && (siteId == null || r.Items.Any(i => i.Host!.SiteId == siteId)))
            .OrderByDescending(r => r.Status == RunStatus.WaitingApproval)
            .ThenBy(r => r.CreatedAt)
            .Select(r => new
            {
                r.Id,
                r.Status,
                PlanName = r.Runbook!.Name,
                WaveName = r.Waves.Where(w => w.Order == r.CurrentWave).Select(w => w.Name).FirstOrDefault(),
            })
            .ToListAsync(ct);

        var first = runs.FirstOrDefault();
        return new RunAttentionDto(
            runs.Count(r => r.Status == RunStatus.WaitingApproval),
            runs.Count(r => r.Status == RunStatus.Paused),
            first?.Id,
            first?.PlanName,
            first?.WaveName);
    }

    private static async Task<Dictionary<Guid, RunSummaryDto>> LastRunsAsync(AppDbContext db, CancellationToken ct)
    {
        var latestIds = await db.RunbookRuns
            .GroupBy(r => r.RunbookId)
            .Select(g => g.OrderByDescending(r => r.CreatedAt).Select(r => r.Id).First())
            .ToListAsync(ct);
        return (await ProjectRuns(db.RunbookRuns.Where(r => latestIds.Contains(r.Id))).ToListAsync(ct)).ToDictionary(r => r.RunbookId);
    }

    private static Task<IResult> StartRun(Guid id, ClaimsPrincipal user, AppDbContext db, FeatureFlags features, AuditLog audit, CancellationToken ct) =>
        // Unter der Sperre der Engine: sonst startet der Zeitplan im selben Moment einen zweiten Lauf desselben Plans
        RunbookEngine.ExclusiveAsync<IResult>(async () =>
        {
            var target = await db.Runbooks.Where(r => r.Id == id).Select(r => r.Target).FirstOrDefaultAsync(ct);
            foreach (var needed in new[] { target == PlanTarget.Containers ? Feature.AppUpdates : Feature.PatchJobs, Feature.Automation })
            {
                if (!features.IsOn(needed))
                {
                    return Results.Problem(FeatureFlags.DisabledMessage(needed), statusCode: StatusCodes.Status403Forbidden);
                }
            }

            RunbookRun run;
            try
            {
                run = await RunbookEngine.StartRunAsync(db, id, $"admin:{user.Identity!.Name}", DateTime.UtcNow, notAfter: null, ct);
            }
            catch (InvalidOperationException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
            }

            audit.Add("runbook.run-started", run.Runbook!.Name);
            await db.SaveChangesAsync(ct);
            return Results.Ok(await ProjectRuns(db.RunbookRuns.Where(r => r.Id == run.Id)).SingleAsync(ct));
        }, ct);

    private static async Task<IResult> ListRuns(Guid? runbookId, Guid? siteId, int? limit, AppDbContext db, CancellationToken ct)
    {
        var query = db.RunbookRuns.AsQueryable();
        if (runbookId is not null)
        {
            query = query.Where(r => r.RunbookId == runbookId);
        }

        if (siteId is not null)
        {
            query = query.Where(r => r.Items.Any(i => i.Host!.SiteId == siteId));
        }

        return Results.Ok(await ProjectRuns(query.OrderByDescending(r => r.CreatedAt).Take(Math.Clamp(limit ?? 30, 1, 200))).ToListAsync(ct));
    }

    private static async Task<IResult> GetRun(Guid id, AppDbContext db, CancellationToken ct)
    {
        var summary = await ProjectRuns(db.RunbookRuns.Where(r => r.Id == id)).SingleOrDefaultAsync(ct);
        if (summary is null)
        {
            return Results.NotFound();
        }

        var run = await db.RunbookRuns.AsNoTracking().Include(r => r.Waves).Include(r => r.Items).AsSplitQuery().SingleAsync(r => r.Id == id, ct);
        var stacks = (await db.StackUpdateJobs.AsNoTracking().Where(j => j.RunItem!.RunId == id).OrderBy(j => j.StackName).ToListAsync(ct))
            .ToLookup(j => j.RunItemId, j => new RunStackDto(j.Id, j.StackName, j.Status, j.Log));
        var waves = run.Waves.OrderBy(w => w.Order).Select(w => new RunWaveDto(
            w.Order, w.Name, w.Scope, w.AllowReboot, w.RequireApproval, w.Approved,
            run.Items.Where(i => i.WaveOrder == w.Order).OrderBy(i => i.HostName, StringComparer.OrdinalIgnoreCase)
                .Select(i => new RunItemDto(i.Id, i.HostId, i.HostName, i.Status, i.JobId, i.Message, i.StartedAt, i.FinishedAt,
                    stacks.Contains(i.Id) ? stacks[i.Id].ToList() : null)).ToList(),
            w.SnapshotBeforePatch, w.RequireBackupWithinHours, w.PauseAfterMinutes, w.RemoveOldKernels, w.ContainerInclude, w.ContainerExclude, w.RunAppScripts,
            w.IncludePortainerStacks)).ToList();

        return Results.Ok(new RunDetailDto(summary, waves));
    }

    /// <summary>
    /// Fortsetzen, Freigeben, Abbrechen: unter der Sperre der Engine und erst darin geladen. Sonst legt ein Takt, der den Lauf
    /// noch als aktiv gelesen hat, nach dem Abbrechen weitere Patch-Jobs an.
    /// </summary>
    private static Task<IResult> Control(Guid id, string action, AppDbContext db, AuditLog audit, CancellationToken ct) =>
        RunbookEngine.ExclusiveAsync<IResult>(async () =>
        {
            var run = await db.RunbookRuns.Include(r => r.Runbook).Include(r => r.Waves).Include(r => r.Items).AsSplitQuery().SingleOrDefaultAsync(r => r.Id == id, ct);
            if (run is null)
            {
                return Results.NotFound();
            }

            var error = action switch
            {
                "continue" => RunbookEngine.Continue(run),
                "approve" => RunbookEngine.Approve(run),
                _ => await RunbookEngine.CancelAsync(db, run, DateTime.UtcNow, ct),
            };
            if (error is not null)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status409Conflict);
            }

            audit.Add($"runbook.run-{action}", run.Runbook!.Name);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }, ct);
}
