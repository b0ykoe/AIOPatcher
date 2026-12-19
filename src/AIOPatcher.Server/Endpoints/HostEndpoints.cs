using System.Text.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Security;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

/// <summary>Dashboard-API für Hosts, Enrollment-Tokens und die Übersicht.</summary>
public static class HostEndpoints
{
    public enum HostStatus
    {
        Online,
        Offline,
        Pending, // registriert, aber noch kein Check-in
        Revoked,
    }

    public sealed record HostSummaryDto(
        Guid Id,
        Guid SiteId,
        string SiteName,
        string Name,
        string Hostname,
        OsFamily OsFamily,
        string? OsName,
        string? OsVersion,
        string? AgentVersion,
        DateTime? LastSeenAt,
        DateTime? LastScanAt,
        HostStatus Status,
        bool RebootRequired,
        bool NativeAutoUpdatesEnabled,
        int PendingUpdates,
        int SecurityUpdates,
        AutoPatchDto AutoPatch,
        string? ScheduledRunbook,
        string? Tags,
        int KevUpdates,
        int ContainerUpdates,
        bool Mapped,
        Guid? PlanId = null,
        string? PlanGroup = null,
        PlanVia? PlanVia = null,
        UsageDto? Usage = null,
        string? Channel = null,
        string? AgentUpdate = null,
        HostMappingDto? Mapping = null,
        AgentPolicyReport? Policy = null,
        bool PlanExcluded = false,
        SupportStatus? Support = null,
        int HeldUpdates = 0,
        int HeldSecurityUpdates = 0,
        int ProgramUpdates = 0,
        int KevCves = 0,
        string? AgentUpdateReason = null,
        int KevNoFix = 0,
        int KevNotRelevant = 0);

    /// <summary>Zuordnung zu einer Proxmox-VM bzw. einem Hetzner-Server, für Listen ("pve · VM 131").</summary>
    public sealed record HostMappingDto(Guid IntegrationId, string IntegrationName, IntegrationType Type, string ExternalId, bool Manual);

    /// <summary>Letzte Auslastung (für Listen): CPU %, RAM %, vollster Datenträger %.</summary>
    public sealed record UsageDto(DateTime At, double Cpu, float Memory, float? Disk);

    /// <summary>Host einem Patch-Plan (und optional einer Gruppe) zuordnen; PlanId null = aus allen Plänen nehmen (Regeln bleiben).</summary>
    public sealed record PlanAssignmentRequest(Guid? PlanId, Guid? GroupId);

    public sealed record BulkPlanAssignmentRequest(Guid[] HostIds, Guid? PlanId, Guid? GroupId);

    public sealed record BulkHostsRequest(Guid[] HostIds);

    /// <summary>Days: Bitmaske Mo=1, Di=2, Mi=4, Do=8, Fr=16, Sa=32, So=64. Start in Ortszeit des Servers.</summary>
    public sealed record AutoPatchDto(
        bool Enabled,
        PatchScope Scope,
        bool AllowReboot,
        int Days,
        TimeOnly Start,
        int DurationMinutes,
        DateTime? NextWindowStart = null,
        DateTime? NextWindowEnd = null,
        DateTime? LastWindowStart = null,
        string? LastWindowNote = null,
        bool WindowOpenNow = false);


/// <param name="UpdateHosts">Hosts, deren Agent den AIOPatcher-Server aktualisieren kann (Setup mit aiopatcher-update).</param>
    /// <param name="RunningUpdateJob">Laufender bzw. wartender Server-Update-Job.</param>
    /// <param name="RepositoryUrl">Repository auf GitHub, für den Link an der Versionsanzeige (Patchnotes).</param>
    public sealed record ServerInfoDto(string Version, string TimeZone, DateTime NowUtc, string? LatestVersion, string? ReleaseUrl, bool UpdateAvailable,
        IReadOnlyList<ServerUpdateHostDto>? UpdateHosts = null, Guid? RunningUpdateJob = null, string? RepositoryUrl = null);

    public sealed record ServerUpdateHostDto(Guid Id, string Name);

    public sealed record ServerUpdateRequest(Guid HostId);

    /// <param name="FailedAttempts">Wie oft dieses Update auf dem Host schon gescheitert ist (aus den letzten Patch-Jobs).</param>
    /// <param name="LastFailureCode">Fehlercode des letzten Versuchs, z. B. "0x800F0991".</param>
    public sealed record UpdateDto(string Name, string? CurrentVersion, string? AvailableVersion, bool IsSecurity, string? Classification, DateTime FirstSeenAt, bool IsHeld,
        string? Cves, bool IsKev, double? MaxEpss, double? MaxCvss, int FailedAttempts = 0, string? LastFailureCode = null, DateTime? LastFailureAt = null);

    /// <param name="UpdateAvailable">Zählt als Update: neues Image, das der Agent hier einspielen kann (<see cref="ContainerRules"/>). Apps mit Update-Skript: siehe <paramref name="Recipe"/>.</param>
    /// <param name="NewImage">In der Registry liegt ein neues Image, auch wenn es sich hier nicht einspielen lässt (dann sagt <paramref name="UpdateBlocker"/>, warum).</param>
    /// <param name="Cleanup">Fall zum Aufräumen: "noFile" (Compose-Datei fehlt), "noService" (übrig geblieben) oder "backup" (alter Stand eines abgebrochenen Updates).</param>
    /// <param name="UpdateBlocker">Warum "Aktualisieren" nicht geht: "portainer", "noFile", "noService", "agent" (Agent zu alt) oder ein Grund aus <see cref="RecreateState"/>; null = geht.</param>
    /// <param name="Recipe">Update-Rezept des Compose-Projekts (z. B. mailcow update.sh): ersetzt "Aktualisieren" durch das Skript der App.</param>
    /// <param name="LocalImage">Image aus keiner Registry (selbst gebaut); ohne <paramref name="BaseImage"/> nicht prüfbar.</param>
    /// <param name="BaseImage">Selbst gebaut per Compose: Basis-Image; UpdateAvailable bezieht sich dann darauf (Update = neu bauen).</param>
    /// <param name="ComposeFiles">Compose-Dateien laut Labels, durch Komma getrennt (für die Stack-Zeile).</param>
    /// <param name="Portainer">Sein Stack in einer verbundenen Portainer-Instanz: Darüber lässt er sich aktualisieren, aber nur der ganze Stack.</param>
    /// <param name="FailedUpdateJob">Der letzte Update-Job seines Stacks ist gescheitert (und nicht als gesehen abgehakt); null = nicht.</param>
    /// <param name="Protected">Vor dem Löschen geschützt, wodurch: "host", "stack" oder "container" (<see cref="ContainerProtections"/>); null = nicht.</param>
    public sealed record ContainerDto(string Name, string Image, string? State, bool UpdateAvailable, DateTime? CheckedAt, string? CheckError, bool Pinned, DateTime? SeenAt = null,
        string? Compose = null, string? UpdateBlocker = null, int? ExitCode = null, DateTime? StartedAt = null, DateTime? FinishedAt = null, string? Health = null,
        string? RestartPolicy = null, bool LocalImage = false, string? BaseImage = null, ContainerVulnsDto? Vulns = null, ContainerRecipeDto? Recipe = null,
        string? ComposeFiles = null, bool NewImage = false, string? Cleanup = null, ContainerPortainerDto? Portainer = null,
        Guid? FailedUpdateJob = null, string? Protected = null);

    /// <param name="Containers">Container im ganzen Stack.</param>
    /// <param name="Blocker">Warum er sich nicht ausrollen lässt (<see cref="PortainerHostStacks"/>); null = geht.</param>
    public sealed record ContainerPortainerDto(Guid IntegrationId, int StackId, string Stack, string Portainer, bool Git, string? GitRef, int Containers, string? Blocker);

    /// <param name="Allowed">Lokale Policy des Hosts erlaubt es (allowUpdateRecipes).</param>
    /// <param name="Note">Hinweis für den Bestätigungsdialog in der Sprache der Anfrage.</param>
    /// <param name="Available">Neuere Version; null = aktuell oder nicht geprüft (<paramref name="CheckedAt"/> null).</param>
    /// <param name="CheckError">Warum die letzte Prüfung auf eine neue Version scheiterte.</param>
    public sealed record ContainerRecipeDto(string Id, string Name, string App, string? Docs, string? Note, bool Allowed,
        string? Installed = null, string? Available = null, DateTime? CheckedAt = null, string? CheckError = null);

    /// <param name="State">"ok" (abgeglichen), "pending" (Paketliste oder Abgleich steht aus), "unsupported" (Image ohne
    /// prüfbare Paketdatenbank, Error sagt warum), "agent" (Agent zu alt), "off" (CVE-Abgleich ausgeschaltet).</param>
    public sealed record ContainerVulnsDto(string State, int Count, int Kev, double? MaxEpss, string? Os, int Packages, DateTime? ScannedAt, string? Error);

    /// <param name="Package">Quellpaket, wie OSV es kennt (z. B. "apache2").</param>
    /// <param name="Installed">Was davon wirklich im Image steckt (z. B. "apache2-utils"); null, wenn es genauso heißt.</param>
    /// <param name="Unimportant">Debian stuft die Luecke fuer dieses Paket als unwichtig ein: Dafuer kommt kein Update.</param>
    public sealed record ContainerVulnDto(string Cve, string Package, string? InstalledVersion, bool IsKev, string? KevName, double? Epss, double? EpssPercentile,
        string? Installed = null, bool Unimportant = false);

    public sealed record ContainerVulnListDto(string Name, string Image, string? Os, int Packages, DateTime? ScannedAt, IReadOnlyList<ContainerVulnDto> Items);
    public sealed record AddressDto(string Address, int? PrefixLength, string? InterfaceName, string? SubnetName);

    public sealed record HostDetailDto(
        HostSummaryDto Summary,
        string? KernelVersion,
        TimeSpan? Uptime,
        DateTime EnrolledAt,
        DateTime CertificateExpiresAt,
        IReadOnlyList<UpdateDto> Updates,
        IReadOnlyList<AddressDto> Addresses,
        Guid? IntegrationId,
        string? IntegrationName,
        string? ExternalId,
        IReadOnlyList<ContainerDto> Containers,
        AgentUpdateDto? AgentUpdate = null,
        int AgentProtocol = 0,
        IReadOnlyList<HostModuleDto>? Modules = null,
        IReadOnlyList<BrokenAptSource>? BrokenSources = null,
        bool AutoFixSources = false,
        RebootCheckResult? RebootCheck = null,
        int? UpdateScanHours = null,
        int? ImageCheckHours = null,
        DateTime? LastScanAt = null,
        bool MappingManual = false,
        ContainerManagementEndpoints.ManagementDto? ContainerManagement = null,
        ReleaseReadinessReport? Release = null,
        IReadOnlyList<HostPlanDto>? OtherPlans = null);

    /// <summary>Weitere Pläne, die den Host erfassen: Container-Pläne und reaktive. Der normale Patch-Plan steht in der Zusammenfassung.</summary>
    public sealed record HostPlanDto(Guid Id, string Name, PlanTarget Target, bool Reactive, bool Enabled, string Group);

    /// <summary>Modul des Agents: vorhanden, lokal (policy.json) oder im Dashboard abgeschaltet. Required = nicht abschaltbar.</summary>
    public sealed record HostModuleDto(string Id, bool Available, bool DisabledLocally, bool DisabledInDashboard, bool Required, IReadOnlyList<string> Actions);

    public sealed record ModuleToggleRequest(bool Enabled);

    /// <summary>
    /// Available: Server hat eine neuere Agent-Version. Blocked: diese ist hier gescheitert und wird nicht erneut angeboten.
    /// State/Reason/NextOfferAt: siehe <see cref="AgentUpdateStatus"/>.
    /// </summary>
    public sealed record AgentUpdateDto(
        string LatestVersion,
        bool Available,
        bool Blocked,
        AgentUpdateOutcome? LastOutcome,
        string? FromVersion,
        string? ToVersion,
        string? Message,
        DateTime? At,
        string State = AgentUpdateStatus.Current,
        string? Reason = null,
        DateTime? NextOfferAt = null);

    public sealed record OverviewDto(
        int Sites,
        int Hosts,
        int Online,
        int Offline,
        int PendingUpdates,
        int SecurityUpdates,
        int HostsWithSecurityUpdates,
        int RebootRequired,
        int NativeAutoUpdateConflicts,
        int AutoPatchHosts,
        int RunningJobs,
        FreezeInfoDto? ActiveFreeze,
        int KevHosts,
        int KevUpdates,
        int ContainerUpdates,
        int HostsWithoutPlan = 0,
        RunbookEndpoints.RunAttentionDto? Attention = null,
        FailedJobsDto? FailedJobs = null,
        int HeldUpdates = 0,
        int ProgramUpdates = 0,
        int KevCves = 0,
        IReadOnlyList<FirmwareUpdateDto>? Firmware = null,
        int KevNoFix = 0,
        int KevNoFixHosts = 0,
        int KevNotRelevant = 0);

    /// <summary>OPNsense-Firewall mit offenem Firmware-Update (Einstellungen → Integrationen).</summary>
    public sealed record FirmwareUpdateDto(Guid Id, string Name, string? Current, string? Latest, int Packages);

    /// <summary>Fehlgeschlagene Jobs der letzten Tage (Startseite: „Was dich braucht"). Bei genau einem: der Job selbst.</summary>
    public sealed record FailedJobsDto(int Count, int Days, Guid? JobId, string? HostName);

    public sealed record FreezeInfoDto(Guid Id, string Name, Guid? SiteId, DateTime EndsAt);

    public sealed record CreateEnrollmentTokenRequest(Guid SiteId, string? Label);

    public sealed record EnrollmentTokenCreatedDto(
        Guid Id,
        string Token,
        DateTime ExpiresAt,
        string ServerUrl,
        string CaFingerprintSha256,
        string? WindowsInstallScriptSha256,
        string? PublicUrl = null,
        string? LinuxInstallScriptSha256 = null,
        string? AgentSha256 = null);

    public sealed record EnrollmentTokenDto(Guid Id, Guid SiteId, string? Label, DateTime CreatedAt, DateTime ExpiresAt);

    /// <summary>Ein Treffer der Update-Suche: dieser Host hat dieses Update offen.</summary>
    public sealed record UpdateSearchHitDto(Guid HostId, string HostName, string SiteName, string Name, string? Version, bool IsSecurity, DateTime FirstSeenAt);

    /// <summary>Stand einer Anmeldung: Hat sich mit diesem Token schon ein Host gemeldet? (Für „Host hinzufügen“.)</summary>
    /// <param name="Reported">Der Agent hat sich nach der Anmeldung auch gemeldet (Systemdaten da).</param>
    public sealed record EnrollmentStateDto(Guid? HostId, string? HostName, bool Reported, bool Expired);

    public static void MapHostEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        var op = api.MapGroup("").RequireAuthorization(UserAccounts.OperatorPolicy);

        api.MapGet("/overview", GetOverview);
        api.MapGet("/hosts", GetHosts);
        api.MapGet("/hosts.csv", HostsCsv);
        api.MapGet("/updates/hosts", SearchUpdates);
        api.MapGet("/hosts/{id:guid}", GetHost);
        api.MapGet("/hosts/{id:guid}/updates.csv", HostUpdatesCsv);
        op.MapPut("/hosts/{id:guid}/plan", (Guid id, PlanAssignmentRequest request, AppDbContext db, AuditLog audit, CancellationToken ct) =>
            AssignPlanAsync([id], request.PlanId, request.GroupId, db, audit, ct));
        op.MapPost("/hosts/plan/include", (BulkHostsRequest request, AppDbContext db, AuditLog audit, CancellationToken ct) =>
            IncludeInPlansAsync(request.HostIds ?? [], db, audit, ct));
        op.MapPut("/hosts/plan", (BulkPlanAssignmentRequest request, AppDbContext db, AuditLog audit, CancellationToken ct) =>
            AssignPlanAsync(request.HostIds ?? [], request.PlanId, request.GroupId, db, audit, ct));
        api.MapGet("/server-info", async (ServerClock clock, ReleaseCheck releases, AIOPatcherOptions options, AppDbContext db, CancellationToken ct) =>
        {
            var hosts = (await db.Hosts.AsNoTracking().Where(h => !h.IsRevoked && h.ReportedModules != null && h.ReportedModules.Contains(AgentModules.ServerUpdate))
                    .OrderBy(h => h.Name).ToListAsync(ct))
                .Where(h => ModuleJson.Usable(h, AgentModules.ServerUpdate) && ModuleJson.Supports(h, AgentModules.ServerUpdate, ModuleActions.Update))
                .Select(h => new ServerUpdateHostDto(h.Id, h.Name))
                .ToList();
            var running = await db.Jobs.AsNoTracking()
                .Where(j => j.Type == JobType.ServerUpdate && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
                .Select(j => (Guid?)j.Id).FirstOrDefaultAsync(ct);
            return new ServerInfoDto(AgentDownloads.AgentVersion, clock.ZoneName, DateTime.UtcNow,
                releases.Latest?.Version, releases.Latest?.Url, releases.UpdateAvailable, hosts, running, options.RepositoryUrl);
        });
        api.MapPost("/server/update", StartServerUpdate).RequireAuthorization(UserAccounts.AdminPolicy);
        // Einstellungen → Allgemein: "Jetzt prüfen" (höchstens einmal pro Minute, sonst gilt das letzte Ergebnis)
        api.MapPost("/server/check-update", async (ReleaseCheck releases, CancellationToken ct) =>
        {
            var checkedNow = await releases.CheckNowAsync(ct);
            return Results.Ok(new { checkedNow, checkedAt = releases.CheckedAt, error = releases.NotPossibleReason() ?? releases.LastError, latestVersion = releases.Latest?.Version, updateAvailable = releases.UpdateAvailable });
        }).RequireAuthorization(UserAccounts.AdminPolicy);
        op.MapPost("/hosts/{id:guid}/revoke", RevokeHost);
        op.MapPost("/hosts/{id:guid}/agent-update/retry", RetryAgentUpdate);
        op.MapPost("/hosts/{id:guid}/agent-update/now", UpdateAgentNow);
        op.MapPost("/hosts/agent-update/now", (BulkHostsRequest? request, AppDbContext db, AuditLog audit, AgentDownloads downloads, FeatureFlags features, CancellationToken ct) =>
            UpdateAllAgentsNow(db, audit, downloads, features, ct, request?.HostIds));
        op.MapDelete("/hosts/{id:guid}/reboot-check", DismissRebootCheck);
        op.MapPost("/hosts/{id:guid}/containers/recheck", RecheckContainers);
        op.MapPost("/hosts/{id:guid}/release-check", RecheckRelease);
        op.MapPost("/hosts/release-check", RecheckAllReleases);
        api.MapGet("/hosts/{id:guid}/containers/{name}/vulnerabilities", ContainerVulnerabilities);
        op.MapPost("/hosts/{id:guid}/containers/{name}/update", UpdateContainer);
        op.MapPost("/hosts/{id:guid}/containers/update-all", UpdateAllContainers);
        op.MapPut("/hosts/{id:guid}/modules/{module}", ToggleModule);
        op.MapDelete("/hosts/{id:guid}", DeleteHost).RequireAuthorization(UserAccounts.AdminPolicy);

        api.MapGet("/enrollment-tokens", GetEnrollmentTokens);
        api.MapGet("/enrollment-tokens/{id:guid}/state", EnrollmentState);
        op.MapPost("/enrollment-tokens", CreateEnrollmentToken);
        op.MapDelete("/enrollment-tokens/{id:guid}", DeleteEnrollmentToken);
    }

    /// <summary>Ohne Update-Zahlen; die ergänzt <see cref="EnrichAsync"/>. (Öffentlich für Tests.)</summary>
    public static IQueryable<HostSummaryDto> ProjectSummaries(IQueryable<ManagedHost> hosts, DateTime onlineSince) =>
        hosts.Select(h => new HostSummaryDto(
            h.Id,
            h.SiteId,
            h.Site!.Name,
            h.Name,
            h.Hostname,
            h.OsFamily,
            h.OsName,
            h.OsVersion,
            h.AgentVersion,
            h.LastSeenAt,
            h.LastScanAt,
            h.IsRevoked ? HostStatus.Revoked
                : h.LastSeenAt == null ? HostStatus.Pending
                : h.LastSeenAt >= onlineSince ? HostStatus.Online
                : HostStatus.Offline,
            h.RebootRequired,
            h.NativeAutoUpdatesEnabled,
            0, // Updates: HostUpdates, siehe EnrichAsync
            0,
            new AutoPatchDto(false, PatchScope.Security, false, 0, new TimeOnly(3, 0), 0), // aus dem Patch-Plan, siehe EnrichAsync
            null,
            h.Tags,
            0,
            0,
            h.IntegrationId != null && h.ExternalId != null));

    /// <summary>
    /// Nach dem Laden ergänzen, was sich nicht in SQL rechnen lässt: Patch-Plan des Hosts (ausgewählt, per Regel oder
    /// "alle übrigen") samt nächstem Fenster, der Update-Stand (<see cref="HostUpdates"/>) und die letzte Auslastung.
    /// </summary>
    /// <param name="updates">Schon geladener Update-Stand; null = hier laden.</param>
    public static async Task<List<HostSummaryDto>> EnrichAsync(AppDbContext db, IReadOnlyList<HostSummaryDto> summaries, ServerClock clock, AgentUpdateStates agentStates,
        CancellationToken ct, Dictionary<Guid, HostUpdates>? updates = null)
    {
        var membership = await PatchPlans.ResolveAsync(db, ct);
        var planIds = membership.Values.Select(m => m.PlanId).Distinct().ToList();
        var plans = await db.Runbooks.AsNoTracking().Include(r => r.Waves).Where(r => planIds.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var ids = summaries.Select(s => s.Id).ToList();
        var metrics = await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id) && h.MetricsAt != null)
            .Select(h => new { h.Id, h.Metrics, h.MetricsAt }).ToDictionaryAsync(h => h.Id, ct);
        var channels = await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id) && h.LastChannel != null)
            .Select(h => new { h.Id, h.LastChannel }).ToDictionaryAsync(h => h.Id, h => h.LastChannel, ct);
        var mappings = await db.Hosts.AsNoTracking()
            .Where(h => ids.Contains(h.Id) && h.IntegrationId != null && h.ExternalId != null)
            .Select(h => new { h.Id, Mapping = new HostMappingDto(h.IntegrationId!.Value, h.Integration!.Name, h.Integration.Type, h.ExternalId!, h.MappingManual) })
            .ToDictionaryAsync(x => x.Id, x => x.Mapping, ct);
        var excluded = (await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id) && h.PlanExcluded).Select(h => h.Id).ToListAsync(ct)).ToHashSet();
        var policies = await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id) && h.ReportedPolicy != null)
            .Select(h => new { h.Id, h.ReportedPolicy }).ToDictionaryAsync(h => h.Id, h => PolicyReport.Parse(h.ReportedPolicy), ct);
        updates ??= await HostUpdates.LoadAsync(db, ids, DateTime.UtcNow, ct);
        var now = DateTime.UtcNow;
        var agents = await agentStates.LoadAsync(db, ids, now, ct);
        var today = DateOnly.FromDateTime(now);

        return summaries.Select(s =>
        {
            // Weg des Agents: direkt (intern) oder über den Reverse Proxy
            s = s with { Channel = channels.GetValueOrDefault(s.Id), Mapping = mappings.GetValueOrDefault(s.Id), Policy = policies.GetValueOrDefault(s.Id), PlanExcluded = excluded.Contains(s.Id) };

            var state = updates.GetValueOrDefault(s.Id) ?? HostUpdates.None;
            s = s with
            {
                PendingUpdates = state.System, SecurityUpdates = state.Security, HeldUpdates = state.Held, HeldSecurityUpdates = state.HeldSecurity,
                ContainerUpdates = state.Containers, ProgramUpdates = state.Programs, KevUpdates = state.KevUpdates, KevCves = state.KevCves.Count,
                KevNoFix = state.KevNoFix.Count, KevNotRelevant = state.KevNotRelevant.Count,
            };

            // Sicherheitsunterstützung des Releases: aus den gemeldeten Systemdaten, ohne Abfrage und ohne Schalter.
            s = s with { Support = DistroSupport.Status(s.OsName, s.OsVersion, null, today) };
            if (s.Status != HostStatus.Revoked && agents.GetValueOrDefault(s.Id) is { } agent)
            {
                var hint = AgentHint(agent);
                s = s with { AgentUpdate = hint, AgentUpdateReason = hint is null ? null : agent.Reason };
            }

            if (metrics.TryGetValue(s.Id, out var m) && m.Metrics is not null
                && System.Text.Json.JsonSerializer.Deserialize(m.Metrics, PullJsonContext.Default.HostMetrics) is { } latest)
            {
                s = s with { Usage = new UsageDto(m.MetricsAt!.Value, latest.CpuPercent, MetricsHistory.Percent(latest.MemoryUsed, latest.MemoryTotal), MetricsHistory.FullestDisk(latest)) };
            }

            if (!membership.TryGetValue(s.Id, out var member) || !plans.TryGetValue(member.PlanId, out var plan))
            {
                return s;
            }

            var group = plan.Waves.FirstOrDefault(w => w.Id == member.GroupId);
            var enabled = plan.ScheduleEnabled && plan.ScheduleDays != MaintenanceDays.None;
            var next = enabled ? MaintenanceWindow.Next(plan.ScheduleDays, plan.ScheduleStart, plan.ScheduleDurationMinutes, now, clock.Zone) : null;
            var open = enabled && MaintenanceWindow.Current(plan.ScheduleDays, plan.ScheduleStart, plan.ScheduleDurationMinutes, now, clock.Zone) is not null;
            return s with
            {
                AutoPatch = new AutoPatchDto(enabled, group?.Scope ?? PatchScope.Security, group?.AllowReboot ?? false, (int)plan.ScheduleDays, plan.ScheduleStart,
                    plan.ScheduleDurationMinutes, next?.StartUtc, next?.EndUtc, plan.LastWindowStart, plan.LastWindowNote, open),
                ScheduledRunbook = plan.Name,
                PlanId = plan.Id,
                PlanGroup = member.GroupName,
                PlanVia = member.Via,
            };
        }).ToList();
    }

    /// <summary>
    /// Agent-Version in der Host-Liste: null, wenn es nichts zu sagen gibt. Lite-Agents haben eine eigene Versionsnummer, ob sie
    /// veraltet sind, weiß der Server nicht.
    /// </summary>
    private static string? AgentHint(AgentUpdateStatus.Result agent) => agent.State switch
    {
        AgentUpdateStatus.Current => null,
        AgentUpdateStatus.Waiting => "outdated",
        AgentUpdateStatus.Unavailable when agent.Reason is "lite" or "unknown" => null,
        _ => agent.State,
    };

    /// <summary>Mit siteId nur Hosts, Jobs und Patch-Pausen dieser Site (globale Pausen gelten mit); die Zahl der Sites bleibt gesamt.</summary>
    private static async Task<IResult> GetOverview(Guid? siteId, AppDbContext db, AIOPatcherOptions options, ServerClock clock, AgentUpdateStates agentStates, CancellationToken ct) =>
        Results.Ok(await OverviewAsync(siteId, db, options, clock, agentStates, ct));

    /// <summary>(Öffentlich für Tests.)</summary>
    public static async Task<OverviewDto> OverviewAsync(Guid? siteId, AppDbContext db, AIOPatcherOptions options, ServerClock clock, AgentUpdateStates agentStates, CancellationToken ct)
    {
        var summaries = await ProjectSummaries(db.Hosts.Where(h => !h.IsRevoked && (siteId == null || h.SiteId == siteId)),
            DateTime.UtcNow - options.OfflineAfter).ToListAsync(ct);
        var updates = await HostUpdates.LoadAsync(db, summaries.Select(s => s.Id).ToList(), DateTime.UtcNow, ct);
        var hosts = await EnrichAsync(db, summaries, clock, agentStates, ct, updates);
        var kev = HostUpdates.KevTotals(updates.Values);
        return new OverviewDto(
            Sites: await db.Sites.CountAsync(ct),
            Hosts: hosts.Count,
            Online: hosts.Count(h => h.Status == HostStatus.Online),
            Offline: hosts.Count(h => h.Status == HostStatus.Offline),
            PendingUpdates: hosts.Sum(h => h.PendingUpdates),
            SecurityUpdates: hosts.Sum(h => h.SecurityUpdates),
            HostsWithSecurityUpdates: hosts.Count(h => h.SecurityUpdates > 0),
            RebootRequired: hosts.Count(h => h.RebootRequired),
            NativeAutoUpdateConflicts: hosts.Count(h => h.NativeAutoUpdatesEnabled),
            AutoPatchHosts: hosts.Count(h => h.AutoPatch.Enabled),
            RunningJobs: await db.Jobs.CountAsync(j => (j.Status == JobStatus.Running || j.Status == JobStatus.Queued) && (siteId == null || j.Host!.SiteId == siteId), ct),
            ActiveFreeze: await db.PatchFreezes
                .Where(f => f.StartsAt <= DateTime.UtcNow && f.EndsAt > DateTime.UtcNow && (siteId == null || f.SiteId == null || f.SiteId == siteId))
                .OrderBy(f => f.SiteId != null).ThenByDescending(f => f.EndsAt)
                .Select(f => new FreezeInfoDto(f.Id, f.Name, f.SiteId, f.EndsAt))
                .FirstOrDefaultAsync(ct),
            KevHosts: hosts.Count(h => h.KevCves > 0),
            KevUpdates: hosts.Sum(h => h.KevUpdates),
            ContainerUpdates: hosts.Sum(h => h.ContainerUpdates),
            HostsWithoutPlan: hosts.Count(h => h.PlanId is null && !h.PlanExcluded),
            Attention: await RunbookEndpoints.AttentionAsync(db, siteId, ct),
            FailedJobs: await FailedJobsAsync(db, siteId, ct),
            HeldUpdates: hosts.Sum(h => h.HeldUpdates),
            ProgramUpdates: hosts.Sum(h => h.ProgramUpdates),
            KevCves: kev.Fixable,
            KevNoFix: kev.NoFix,
            KevNoFixHosts: hosts.Count(h => h.KevNoFix > 0),
            KevNotRelevant: kev.NotRelevant,
            Firmware: (await db.Integrations.AsNoTracking()
                    .Where(i => i.Type == IntegrationType.Opnsense && i.Enabled && (siteId == null || i.SiteId == null || i.SiteId == siteId))
                    .OrderBy(i => i.Name).ToListAsync(ct))
                .Select(i => (Integration: i, Firmware: OpnsenseMonitor.Parse(i.StatusJson)))
                .Where(x => x.Firmware is { UpdatesAvailable: true })
                .Select(x => new FirmwareUpdateDto(x.Integration.Id, x.Integration.Name, x.Firmware!.ProductVersion, x.Firmware.LatestVersion, x.Firmware.PackageUpdates))
                .ToList());
    }

    /// <summary>Wie viele Jobs sind zuletzt gescheitert? „Mit Fehlern erledigt" zählt bewusst nicht mit (das hält niemanden auf).</summary>
    public static readonly TimeSpan FailedJobsWindow = TimeSpan.FromDays(7);

    /// <summary>(Öffentlich für Tests.)</summary>
    public static async Task<FailedJobsDto?> FailedJobsAsync(AppDbContext db, Guid? siteId, CancellationToken ct)
    {
        var since = DateTime.UtcNow - FailedJobsWindow;
        var failed = await db.Jobs.AsNoTracking()
            .Where(j => (j.Status == JobStatus.Failed || j.Status == JobStatus.Rejected) && j.FinishedAt >= since && j.AcknowledgedAt == null
                        && (siteId == null || j.Host!.SiteId == siteId))
            .OrderByDescending(j => j.FinishedAt)
            .Select(j => new { j.Id, HostName = j.Host!.Name })
            .Take(2)
            .ToListAsync(ct);
        if (failed.Count == 0)
        {
            return null;
        }

        var count = await db.Jobs.CountAsync(j => (j.Status == JobStatus.Failed || j.Status == JobStatus.Rejected) && j.FinishedAt >= since
                                                  && j.AcknowledgedAt == null && (siteId == null || j.Host!.SiteId == siteId), ct);
        return new FailedJobsDto(count, (int)FailedJobsWindow.TotalDays,
            count == 1 ? failed[0].Id : null,
            count == 1 ? failed[0].HostName : null);
    }

    private static async Task<IResult> GetHosts(Guid? siteId, AppDbContext db, AIOPatcherOptions options, ServerClock clock, AgentUpdateStates agentStates, CancellationToken ct)
    {
        var query = db.Hosts.AsQueryable();
        if (siteId is not null)
        {
            query = query.Where(h => h.SiteId == siteId);
        }

        var hosts = await EnrichAsync(db, await ProjectSummaries(query, DateTime.UtcNow - options.OfflineAfter).ToListAsync(ct), clock, agentStates, ct);
        return Results.Ok(hosts.OrderBy(h => h.SiteName).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Suchbegriff als LIKE-Muster: Platzhalter im Begriff werden entschärft, sonst findet „%" alles und „_"
    /// jedes Zeichen. Escape-Zeichen ist der Backslash. (Öffentlich für Tests.)
    /// </summary>
    public static string LikePattern(string term) =>
        $"%{term.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";

    /// <summary>
    /// Suche in den anstehenden Updates (Befehlspalette): „Welche Hosts brauchen KB5050009?" Trifft auf den Titel
    /// und auf die angebotene Version bzw. KB-Nummer, ohne Rücksicht auf Groß- und Kleinschreibung.
    /// </summary>
    private static async Task<IResult> SearchUpdates(string? q, Guid? siteId, AppDbContext db, CancellationToken ct)
    {
        var term = (q ?? "").Trim();
        if (term.Length is < 3 or > 100)
        {
            return Results.Ok(Array.Empty<UpdateSearchHitDto>());
        }

        var pattern = LikePattern(term);
        return Results.Ok(await db.PendingUpdates.AsNoTracking()
            .Where(u => (siteId == null || u.Host!.SiteId == siteId)
                        && (EF.Functions.Like(u.Name, pattern, "\\")
                            || (u.AvailableVersion != null && EF.Functions.Like(u.AvailableVersion, pattern, "\\"))))
            .OrderByDescending(u => u.IsSecurity).ThenBy(u => u.Host!.Name).ThenBy(u => u.Name)
            .Take(20)
            .Select(u => new UpdateSearchHitDto(u.HostId, u.Host!.Name, u.Host.Site!.Name, u.Name, u.AvailableVersion, u.IsSecurity, u.FirstSeenAt))
            .ToListAsync(ct));
    }

    /// <summary>Hostliste als CSV, im Umfang der gewählten Site (für eine Tabelle oder die Dokumentation).</summary>
    private static async Task<IResult> HostsCsv(Guid? siteId, AppDbContext db, AIOPatcherOptions options, ServerClock clock, AgentUpdateStates agentStates, CancellationToken ct)
    {
        var query = db.Hosts.AsQueryable();
        if (siteId is not null)
        {
            query = query.Where(h => h.SiteId == siteId);
        }

        var hosts = (await EnrichAsync(db, await ProjectSummaries(query, DateTime.UtcNow - options.OfflineAfter).ToListAsync(ct), clock, agentStates, ct))
            .OrderBy(h => h.SiteName).ThenBy(h => h.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var sep = Csv.Separator;
        var sb = new System.Text.StringBuilder();
        string[] header = L.IsGerman
            ? ["Host", "Hostname", "Site", "System", "Version", "Status", "Agent", "Zuletzt gesehen (UTC)", "Zuletzt geprüft (UTC)", "Offene Updates",
                "Security", "KEV", "Neustart nötig", "Auto-Patch", "Patch-Plan", "Eigene Updates", "Tags", "Container-Updates", "Programm-Updates", "Zurückgehalten",
                "KEV ohne Fix", "KEV nicht relevant"]
            : ["Host", "Hostname", "Site", "System", "Version", "Status", "Agent", "Last seen (UTC)", "Last scan (UTC)", "Pending updates",
                "Security", "KEV", "Reboot required", "Auto-patch", "Patch plan", "Own updates", "Tags", "Container updates", "Program updates", "Held",
                "KEV without fix", "KEV not relevant"];
        sb.AppendLine(Csv.Row(header, sep));
        foreach (var h in hosts)
        {
            sb.AppendLine(Csv.Row(
            [
                h.Name, h.Hostname, h.SiteName, h.OsName ?? h.OsFamily.ToString(), h.OsVersion ?? "", h.Status.ToString(), h.AgentVersion ?? "",
                Csv.Time(h.LastSeenAt), Csv.Time(h.LastScanAt), Csv.Num(h.PendingUpdates), Csv.Num(h.SecurityUpdates), Csv.Num(h.KevCves),
                Csv.YesNo(h.RebootRequired), Csv.YesNo(h.AutoPatch.Enabled), h.ScheduledRunbook ?? "", Csv.YesNo(h.NativeAutoUpdatesEnabled), h.Tags ?? "",
                Csv.Num(h.ContainerUpdates), Csv.Num(h.ProgramUpdates), Csv.Num(h.HeldUpdates), Csv.Num(h.KevNoFix), Csv.Num(h.KevNotRelevant),
            ], sep));
        }

        var site = siteId is not null && hosts.Count > 0 ? hosts[0].SiteName : "all";
        return Csv.File(sb.ToString(), Csv.FileName($"aiopatcher-hosts-{site}-{DateTime.UtcNow:yyyy-MM-dd}.csv"));
    }

    /// <summary>Offene Updates eines Hosts als CSV; scope=security nur die Security-Updates.</summary>
    private static async Task<IResult> HostUpdatesCsv(Guid id, string? scope, AppDbContext db, CancellationToken ct)
    {
        var host = await db.Hosts.AsNoTracking().Where(h => h.Id == id).Select(h => new { h.Name, h.OsFamily, h.SiteId }).SingleOrDefaultAsync(ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        var held = (await HoldSet.LoadAsync(db, DateTime.UtcNow, ct)).PatternsFor(id, host.SiteId);
        var onlySecurity = string.Equals(scope, "security", StringComparison.OrdinalIgnoreCase);
        var updates = await db.PendingUpdates.AsNoTracking()
            .Where(u => u.HostId == id && (!onlySecurity || u.IsSecurity))
            .OrderByDescending(u => u.IsSecurity).ThenBy(u => u.Name)
            .Take(5000)
            .Select(u => new { u.Name, u.CurrentVersion, u.AvailableVersion, u.IsSecurity, u.Classification, u.Cves, u.IsKev, u.MaxCvss, u.MaxEpss, u.FirstSeenAt })
            .ToListAsync(ct);

        var sep = Csv.Separator;
        var windows = host.OsFamily == OsFamily.Windows;
        var sb = new System.Text.StringBuilder();
        string[] header = L.IsGerman
            ? [windows ? "Update" : "Paket", "Installiert", windows ? "KB" : "Verfügbar", "Security", windows ? "Klassifizierung" : "Quelle",
                "CVEs", "KEV", "CVSS", "EPSS", "Anstehend seit (UTC)", "Zurückgehalten"]
            : [windows ? "Update" : "Package", "Installed", windows ? "KB" : "Available", "Security", windows ? "Classification" : "Source",
                "CVEs", "KEV", "CVSS", "EPSS", "Pending since (UTC)", "Held"];
        sb.AppendLine(Csv.Row(header, sep));
        foreach (var u in updates)
        {
            sb.AppendLine(Csv.Row(
            [
                u.Name, u.CurrentVersion ?? "", u.AvailableVersion ?? "", Csv.YesNo(u.IsSecurity), u.Classification ?? "",
                u.Cves ?? "", Csv.YesNo(u.IsKev),
                u.MaxCvss?.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                u.MaxEpss?.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture) ?? "",
                Csv.Time(u.FirstSeenAt), Csv.YesNo(HoldSet.IsHeld(held, u.Name)),
            ], sep));
        }

        var what = onlySecurity ? "security" : "updates";
        return Csv.File(sb.ToString(), Csv.FileName($"aiopatcher-{what}-{host.Name}-{DateTime.UtcNow:yyyy-MM-dd}.csv"));
    }

    private static async Task<IResult> GetHost(Guid id, AppDbContext db, AIOPatcherOptions options, ServerClock clock, FeatureFlags features, AgentUpdateStates agentStates,
        ScanSchedule schedule, CancellationToken ct)
    {
        var summary = await ProjectSummaries(db.Hosts.Where(h => h.Id == id), DateTime.UtcNow - options.OfflineAfter).SingleOrDefaultAsync(ct);
        if (summary is null)
        {
            return Results.NotFound();
        }

        summary = (await EnrichAsync(db, [summary], clock, agentStates, ct))[0];

        var host = await db.Hosts.AsNoTracking().Include(h => h.Integration).SingleAsync(h => h.Id == id, ct);
        var updates = await db.PendingUpdates.Where(u => u.HostId == id)
            .OrderByDescending(u => u.IsSecurity).ThenBy(u => u.Name)
            .Select(u => new UpdateDto(u.Name, u.CurrentVersion, u.AvailableVersion, u.IsSecurity, u.Classification, u.FirstSeenAt, false, u.Cves, u.IsKev, u.MaxEpss, u.MaxCvss))
            .ToListAsync(ct);
        updates = await WithFailuresAsync(db, id, updates, ct);
        var holds = await PatchRules.HoldsForHostAsync(db, host, DateTime.UtcNow, ct);
        if (holds.Count > 0)
        {
            updates = updates.Select(u => u with { IsHeld = HoldSet.IsHeld(holds, u.Name) }).ToList();
        }
        var addresses = await db.IpAddresses.Where(a => a.HostId == id)
            .OrderBy(a => a.InterfaceName).ThenBy(a => a.Address)
            .Select(a => new AddressDto(a.Address, a.PrefixLength, a.InterfaceName, a.Subnet != null ? a.Subnet.Name : null))
            .ToListAsync(ct);

        var latest = AgentDownloads.AgentVersion;
        var lastScanAt = await db.AgentTasks.AsNoTracking()
            .Where(t => t.HostId == id && t.Module == AgentModules.Updates && t.Action == ModuleActions.Scan && t.Status == JobStatus.Succeeded)
            .MaxAsync(t => (DateTime?)t.FinishedAt, ct);
        var status = (await agentStates.LoadAsync(db, [id], DateTime.UtcNow, ct))[id];
        var agentUpdate = new AgentUpdateDto(latest, host.AgentVersion is not null && !host.AgentVersion.EndsWith("-lite", StringComparison.Ordinal) && AgentDownloads.IsNewer(latest, host.AgentVersion),
            string.Equals(host.AgentUpdateBlockedVersion, latest, StringComparison.Ordinal),
            host.AgentUpdateOutcome, host.AgentUpdateFromVersion, host.AgentUpdateToVersion, host.AgentUpdateMessage, host.AgentUpdateAt,
            status.State, status.Reason, status.NextOfferAt);

        var release = features.IsOn(Feature.ReleaseReadiness)
            ? ReleaseServerModule.Parse(await db.ReleaseReadiness.AsNoTracking().FirstOrDefaultAsync(r => r.HostId == id, ct), schedule.ReleaseChannel)
            : null;

        // Uptime ab Systemstart weiterzählen statt den Wert der letzten Meldung zu zeigen
        var uptime = host.BootedAt is { } booted ? DateTime.UtcNow - booted : host.Uptime;
        return Results.Ok(new HostDetailDto(summary, host.KernelVersion, uptime, host.EnrolledAt, host.CertificateExpiresAt, updates, addresses,
            host.IntegrationId, host.Integration?.Name, host.ExternalId, await ContainersAsync(db, id, ct, features), agentUpdate,
            host.ProtocolVersion, ModulesOf(host), BrokenSourcesOf(host), features.IsOn(Feature.AptSourceFixes),
            features.IsOn(Feature.RebootCheck) ? RebootCheck.Result(host) : null,
            host.UpdateScanHours, host.ImageCheckHours, lastScanAt, host.MappingManual, ContainerManagementEndpoints.Management(host, await ContainerProtections.LoadAsync(db, [id], ct)), release,
            await OtherPlansAsync(db, id, ct)));
    }

    public static async Task<List<HostPlanDto>> OtherPlansAsync(AppDbContext db, Guid hostId, CancellationToken ct)
    {
        var plans = await db.Runbooks.AsNoTracking().Where(r => r.Reactive || r.Target != PlanTarget.System).OrderBy(r => r.Name)
            .Select(r => new { r.Id, r.Name, r.Target, r.Reactive, Enabled = r.Reactive ? r.TriggersEnabled : r.ScheduleEnabled }).ToListAsync(ct);
        if (plans.Count == 0)
        {
            return [];
        }

        var members = await PatchPlans.ResolveAllAsync(db, ct);
        return plans.Where(p => members[p.Id].ContainsKey(hostId))
            .Select(p => new HostPlanDto(p.Id, p.Name, p.Target, p.Reactive, p.Enabled, members[p.Id][hostId].GroupName)).ToList();
    }

    /// <summary>
    /// Wie oft ist ein anstehendes Update auf diesem Host schon gescheitert? Aus den letzten Patch-Jobs, die
    /// Fehlschläge gemeldet haben. So sieht man in der Update-Liste, welches Update immer wieder hängenbleibt.
    /// (Öffentlich für Tests.)
    /// </summary>
    public static async Task<List<UpdateDto>> WithFailuresAsync(AppDbContext db, Guid hostId, List<UpdateDto> updates, CancellationToken ct)
    {
        if (updates.Count == 0)
        {
            return updates;
        }

        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.HostId == hostId && j.Type == JobType.Patch && j.FailedUpdates != null)
            .OrderByDescending(j => j.FinishedAt)
            .Take(20)
            .Select(j => new { j.FinishedAt, j.FailedUpdates })
            .ToListAsync(ct);
        if (jobs.Count == 0)
        {
            return updates;
        }

        var attempts = new Dictionary<string, (int Count, string? Code, DateTime? At)>(StringComparer.OrdinalIgnoreCase);
        foreach (var job in jobs)
        {
            List<UpdateFailure> failures;
            try
            {
                failures = JsonSerializer.Deserialize(job.FailedUpdates!, PullJsonContext.Default.ListUpdateFailure) ?? [];
            }
            catch (JsonException)
            {
                continue;
            }

            foreach (var failure in failures)
            {
                // Der neueste Job kommt zuerst: Code und Zeitpunkt des jüngsten Versuchs gewinnen.
                var seen = attempts.GetValueOrDefault(failure.Name);
                attempts[failure.Name] = (seen.Count + 1, seen.Code ?? failure.Code, seen.At ?? job.FinishedAt);
            }
        }

        return updates
            .Select(u => attempts.TryGetValue(u.Name, out var a) ? u with { FailedAttempts = a.Count, LastFailureCode = a.Code, LastFailureAt = a.At } : u)
            .ToList();
    }

    private static List<BrokenAptSource>? BrokenSourcesOf(ManagedHost host)
    {
        try
        {
            return host.BrokenAptSources is null ? null : JsonSerializer.Deserialize(host.BrokenAptSources, PullJsonContext.Default.ListBrokenAptSource);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<HostModuleDto> ModulesOf(ManagedHost host)
    {
        var disabled = AIOPatcher.Server.Services.Modules.ModuleJson.DisabledInDashboard(host);
        var reported = AIOPatcher.Server.Services.Modules.ModuleJson.Reported(host).ToDictionary(m => m.Id);
        return AgentModules.All.Select(id => reported.TryGetValue(id, out var m)
                ? new HostModuleDto(id, m.Available, m.DisabledLocally, disabled.Contains(id), AgentModules.Required.Contains(id), m.Actions)
                : new HostModuleDto(id, false, false, disabled.Contains(id), AgentModules.Required.Contains(id), []))
            .Where(m => reported.Count == 0 || reported.ContainsKey(m.Id) || m.DisabledInDashboard)
            .ToList();
    }

    /// <summary>Modul für diesen Host an/aus. Aus = der Server vergibt keine Aufträge dafür (Daten und Jobs).</summary>
    private static async Task<IResult> ToggleModule(Guid id, string module, ModuleToggleRequest request, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        if (!AgentModules.All.Contains(module) || AgentModules.Required.Contains(module))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["module"] = [L.T("Dieses Modul lässt sich nicht abschalten.", "This module cannot be turned off.")] });
        }

        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        var disabled = AIOPatcher.Server.Services.Modules.ModuleJson.DisabledInDashboard(host);
        if (request.Enabled ? disabled.Remove(module) : disabled.Add(module))
        {
            host.DisabledModules = disabled.Count == 0 ? null : string.Join(',', disabled.Order());
            audit.Add(request.Enabled ? "host.module.enabled" : "host.module.disabled", $"{host.Name}: {module}", siteId: host.SiteId, hostId: host.Id);
            await db.SaveChangesAsync(ct);
        }

        return Results.NoContent();
    }

    /// <summary>Gescheiterte Agent-Version wieder anbieten (z. B. nachdem die Ursache behoben ist).</summary>
    /// <summary>
    /// "Jetzt aktualisieren": Sperre nach einem gescheiterten Versuch aufheben und das Update beim nächsten Abruf anbieten,
    /// statt bis zu 6 Stunden zu warten. Geht nicht, wenn gar kein Update möglich ist (Grund in der Antwort).
    /// </summary>
    private static async Task<IResult> UpdateAgentNow(Guid id, AppDbContext db, AuditLog audit, AgentDownloads downloads, FeatureFlags features, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        var now = DateTime.UtcNow;
        var blocked = host.AgentUpdateBlockedVersion;
        host.AgentUpdateBlockedVersion = null; // zuerst lösen, damit die Prüfung unten den echten Grund liefert
        var status = AgentUpdateStatus.Evaluate(host, downloads, features, null, now);
        if (status.State == AgentUpdateStatus.Current)
        {
            host.AgentUpdateBlockedVersion = blocked;
            return Results.Problem(L.T("Der Agent ist schon aktuell.", "The agent is already up to date."), statusCode: StatusCodes.Status409Conflict);
        }

        if (status.State == AgentUpdateStatus.Unavailable)
        {
            host.AgentUpdateBlockedVersion = blocked;
            return Results.Problem(status.Reason switch
            {
                "lite" => L.T("Der Lite-Agent aktualisiert sich nicht selbst: Installationsbefehl auf dem Host erneut ausführen.",
                    "The lite agent does not update itself: run the install command on the host again."),
                "featureOff" => FeatureFlags.DisabledMessage(Feature.AgentSelfUpdate),
                "noBuild" => L.T("Für dieses System bzw. diese Architektur liegt kein Agent-Build auf dem Server.",
                    "The server has no agent build for this system or architecture."),
                "unsigned" => L.T("Der Server kann Agent-Updates nicht signieren (kein Update-Schlüssel); Agent per Installationsbefehl aktualisieren.",
                    "The server cannot sign agent updates (no update key); update the agent with the install command."),
                "agentNoUpdate" => L.T("Dieser Agent ist zu alt für Self-Updates: Installationsbefehl auf dem Host erneut ausführen.",
                    "This agent is too old for self-updates: run the install command on the host again."),
                _ => L.T("Der Agent hat sich noch nicht gemeldet.", "The agent has not reported yet."),
            }, statusCode: StatusCodes.Status409Conflict);
        }

        host.AgentUpdateRequestedAt = now;
        audit.Add("agent.update.requested", $"{host.Name}: {host.AgentVersion} → {AgentDownloads.AgentVersion}{(blocked is null ? "" : $" (unblocked {blocked})")}",
            siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <param name="Requested">Hosts, denen das Update beim nächsten Abruf angeboten wird.</param>
    /// <param name="Unavailable">Veraltete Agents, bei denen es so nicht geht, je Grund (lite, featureOff, noBuild, unsigned, agentNoUpdate, unknown).</param>
    public sealed record BulkAgentUpdateDto(int Requested, IReadOnlyDictionary<string, int> Unavailable);

    /// <summary>
    /// "Agents aktualisieren" in der Hostliste: veralteten Agents das Update sofort beim nächsten Abruf anbieten (ohne auf
    /// das Intervall zu warten, auch nach einem gescheiterten Versuch). Mit hostIds nur für die ausgewählten Hosts.
    /// </summary>
    public static async Task<IResult> UpdateAllAgentsNow(AppDbContext db, AuditLog audit, AgentDownloads downloads, FeatureFlags features, CancellationToken ct,
        Guid[]? hostIds = null)
    {
        var now = DateTime.UtcNow;
        var requested = new List<string>();
        var unavailable = new Dictionary<string, int>();
        var query = db.Hosts.Where(h => !h.IsRevoked && h.AgentVersion != null);
        if (hostIds is { Length: > 0 })
        {
            query = query.Where(h => hostIds.Contains(h.Id));
        }

        foreach (var host in await query.ToListAsync(ct))
        {
            var blocked = host.AgentUpdateBlockedVersion;
            host.AgentUpdateBlockedVersion = null;
            var status = AgentUpdateStatus.Evaluate(host, downloads, features, null, now);
            if (status.State is AgentUpdateStatus.Current or AgentUpdateStatus.Unavailable)
            {
                host.AgentUpdateBlockedVersion = blocked;
                if (status.Reason is { } reason)
                {
                    unavailable[reason] = unavailable.GetValueOrDefault(reason) + 1;
                }

                continue;
            }

            host.AgentUpdateRequestedAt = now;
            requested.Add(host.Name);
        }

        if (requested.Count > 0)
        {
            audit.Add("agent.update.requested",
                $"{requested.Count} hosts -> {AgentDownloads.AgentVersion}: {string.Join(", ", requested.Take(20))}{(requested.Count > 20 ? " ..." : "")}");
        }

        await db.SaveChangesAsync(ct);
        return Results.Ok(new BulkAgentUpdateDto(requested.Count, unavailable));
    }

    private static async Task<IResult> RetryAgentUpdate(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        if (host.AgentUpdateBlockedVersion is { } blocked)
        {
            host.AgentUpdateBlockedVersion = null;
            audit.Add("agent.update.retry", $"{host.Name}: {blocked}", siteId: host.SiteId, hostId: host.Id);
            await db.SaveChangesAsync(ct);
        }

        return Results.NoContent();
    }

    /// <summary>
    /// Einen Compose-Container aktualisieren: Job, der auf dem Host das Image zieht und nur diesen Dienst neu erstellt.
    /// Wie Programm-Updates: Schalter "Programm-Updates" und lokal allowAppUpdates + allowPatch All.
    /// </summary>
    /// <summary>
    /// "Jetzt aktualisieren": Job an den Agent auf dem Server-Host; der startet aiopatcher-update (Sicherung, Neustart,
    /// Rückfall). Der Agent prüft zusätzlich policy.json allowServerUpdate.
    /// </summary>
    private static async Task<IResult> StartServerUpdate(ServerUpdateRequest request, ClaimsPrincipal user, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([request.HostId], ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        if (!ModuleJson.Usable(host, AgentModules.ServerUpdate) || !ModuleJson.Supports(host, AgentModules.ServerUpdate, ModuleActions.Update))
        {
            return Results.Problem(L.T("Auf diesem Host meldet der Agent kein aiopatcher-update (Setup) oder ist zu alt.",
                "The agent on this host does not report aiopatcher-update (setup) or is too old."), statusCode: StatusCodes.Status409Conflict);
        }

        var job = new PatchJob
        {
            HostId = host.Id,
            Type = JobType.ServerUpdate,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Summary = L.T($"AIOPatcher-Server aktualisieren (von {AgentDownloads.AgentVersion})", $"Update AIOPatcher server (from {AgentDownloads.AgentVersion})"),
        };
        db.Jobs.Add(job);
        audit.Add("server.update.requested", $"via {host.Name}, from {AgentDownloads.AgentVersion}", siteId: host.SiteId, hostId: host.Id);
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new { jobId = job.Id });
    }

    private static async Task<IResult> UpdateContainer(Guid id, string name, ClaimsPrincipal user, AppDbContext db, AuditLog audit, FeatureFlags features, CancellationToken ct)
    {
        if (!features.IsOn(Feature.AppUpdates))
        {
            return Results.Problem(FeatureFlags.DisabledMessage(Feature.AppUpdates), statusCode: StatusCodes.Status403Forbidden);
        }

        var host = await db.Hosts.FindAsync([id], ct);
        var container = host is null ? null : await db.Containers.FirstOrDefaultAsync(c => c.HostId == id && c.Name == name, ct);
        if (host is null || container is null)
        {
            return Results.NotFound();
        }

        if (!ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.AppUpdate))
        {
            return Results.Problem(L.T("Der Agent auf diesem Host ist zu alt für Container-Updates; er aktualisiert sich gleich selbst.",
                "The agent on this host is too old for container updates; it will update itself shortly."), statusCode: StatusCodes.Status409Conflict);
        }

        // App mit eigenem Update-Skript (z. B. mailcow): das Rezept hat Vorrang vor pull/up des einzelnen Containers
        if (container.UpdateRecipe is { } recipeId)
        {
            return await UpdateViaRecipe(host, container, recipeId, user, db, audit, ct);
        }

        if (container.UpdateBlocker is { } blocker)
        {
            return Results.Problem(ContainerRules.Explain(container, blocker), statusCode: StatusCodes.Status409Conflict);
        }

        var job = new PatchJob
        {
            HostId = id,
            Type = JobType.ContainerUpdate,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Packages = container.Name,
            Summary = L.T($"{container.Name} aktualisieren", $"Update {container.Name}"),
        };
        db.Jobs.Add(job);
        audit.Add("job.created", $"ContainerUpdate {container.Name} ({container.Image}) for {host.Name}", siteId: host.SiteId, hostId: host.Id);
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new { job.Id });
    }

    /// <param name="Project">Nur dieses Compose-Projekt ("Stack aktualisieren"); null = alle Container des Hosts, auch die ohne Compose.</param>
    /// <param name="Containers">Nur diese ("Aktualisieren" für eine Auswahl); null = alle.</param>
    public sealed record ContainerUpdateAllRequest(string? Project = null, IReadOnlyList<string>? Containers = null);

    /// <param name="Skipped">Container mit neuem Image, die nicht dabei sind, mit Grund (Blocker-Schlüssel wie in <see cref="ContainerDto"/> oder "recipe").</param>
    public sealed record ContainerUpdateAllResult(Guid Id, IReadOnlyList<string> Containers, IReadOnlyList<ContainerSkipDto> Skipped);

    public sealed record ContainerSkipDto(string Name, string Reason);

    /// <summary>
    /// Welche Container "Alle aktualisieren" bzw. "Stack aktualisieren" mitnimmt: alles, was als Update zählt (<see cref="ContainerRules"/>).
    /// Apps mit Update-Skript laufen für sich, Fälle zum Aufräumen sind keine Updates. Gestoppte sind dabei; der Agent legt sie neu
    /// an, startet sie aber nicht.
    /// </summary>
    public static (List<string> Update, List<ContainerSkipDto> Skipped) UpdateAllSelection(IEnumerable<ContainerDto> containers, string? project, IReadOnlyCollection<string>? only = null)
    {
        var update = new List<string>();
        var skipped = new List<ContainerSkipDto>();
        foreach (var c in containers.Where(c => (project is null || c.Compose?.Split('/')[0] == project) && (only is null || only.Contains(c.Name))))
        {
            if (c.UpdateAvailable)
            {
                update.Add(c.Name);
            }
            else if (c.NewImage && c.Cleanup is null)
            {
                skipped.Add(new ContainerSkipDto(c.Name, c.UpdateBlocker ?? "recipe"));
            }
        }

        return (update, skipped);
    }

    /// <summary>
    /// Alle Container mit neuem Image (oder die eines Compose-Projekts) in einem Job aktualisieren; der Agent bündelt je Projekt.
    /// Ein Job für alle: So steht am Ende ein Ergebnis da statt vieler einzelner.
    /// </summary>
    private static async Task<IResult> UpdateAllContainers(Guid id, ContainerUpdateAllRequest? request, ClaimsPrincipal user, AppDbContext db, AuditLog audit,
        FeatureFlags features, CancellationToken ct)
    {
        if (!features.IsOn(Feature.AppUpdates))
        {
            return Results.Problem(FeatureFlags.DisabledMessage(Feature.AppUpdates), statusCode: StatusCodes.Status403Forbidden);
        }

        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        if (!ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.AppUpdate))
        {
            return Results.Problem(L.T("Der Agent auf diesem Host ist zu alt für Container-Updates; er aktualisiert sich gleich selbst.",
                "The agent on this host is too old for container updates; it will update itself shortly."), statusCode: StatusCodes.Status409Conflict);
        }

        var project = string.IsNullOrWhiteSpace(request?.Project) ? null : request.Project.Trim();
        var (names, skipped) = UpdateAllSelection(await ContainersAsync(db, id, ct, features), project, request?.Containers);
        if (names.Count == 0)
        {
            return Results.Problem(skipped.Count > 0
                    ? L.T("Kein Container lässt sich hier aktualisieren (siehe Hinweise in der Liste).", "None of the containers can be updated from here (see the hints in the list).")
                    : L.T("Kein Container mit neuem Image.", "No container has a new image."),
                statusCode: StatusCodes.Status409Conflict);
        }

        if (names.Count > 1 && !ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.AppUpdateMany))
        {
            return Results.Problem(L.T("Der Agent auf diesem Host ist zu alt, um mehrere Container auf einmal zu aktualisieren; er aktualisiert sich gleich selbst.",
                "The agent on this host is too old to update several containers at once; it will update itself shortly."), statusCode: StatusCodes.Status409Conflict);
        }

        var taken = ContainerPlans.TakeForJob(names);

        var job = new PatchJob
        {
            HostId = id,
            Type = JobType.ContainerUpdate,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Packages = string.Join(',', taken),
            Summary = taken.Count == 1 ? null
                : project is null ? L.T($"{taken.Count} Container aktualisieren", $"Update {taken.Count} containers")
                : L.T($"Stack {project} aktualisieren ({taken.Count} Container)", $"Update stack {project} ({taken.Count} containers)"),
        };
        db.Jobs.Add(job);
        audit.Add("job.created", $"ContainerUpdate {(project is not null ? $"stack {project}" : request?.Containers is null ? "all" : "selected")}: {string.Join(", ", taken)} for {host.Name}",
            siteId: host.SiteId, hostId: host.Id);
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new ContainerUpdateAllResult(job.Id, taken, skipped));
    }

    /// <summary>
    /// Update-Rezept für das Compose-Projekt des Containers als Job (docker.recipe). Der Job nennt nur Rezept-Id und
    /// Containername; Ordner und Befehl bestimmt der Agent selbst aus seinem eingebauten Rezept.
    /// </summary>
    private static async Task<IResult> UpdateViaRecipe(ManagedHost host, ContainerInfo container, string recipeId, ClaimsPrincipal user, AppDbContext db,
        AuditLog audit, CancellationToken ct)
    {
        var recipe = UpdateRecipeCatalog.Find(recipeId);
        var label = recipe?.Name ?? recipeId;
        if (!ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.Recipe))
        {
            return Results.Problem(L.T("Der Agent auf diesem Host ist zu alt für Update-Rezepte; er aktualisiert sich gleich selbst.",
                "The agent on this host is too old for update recipes; it will update itself shortly."), statusCode: StatusCodes.Status409Conflict);
        }

        if (!container.UpdateRecipeAllowed)
        {
            return Results.Problem(L.T($"Auf dem Host nicht freigegeben. Dort einmal ausführen: sudo aiopatcher-agent policy set {RecipePolicyKey} true",
                $"Not allowed on the host. Run there once: sudo aiopatcher-agent policy set {RecipePolicyKey} true"), statusCode: StatusCodes.Status409Conflict);
        }

        var job = new PatchJob
        {
            HostId = host.Id,
            Type = JobType.ContainerUpdate,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Packages = container.Name,
            Payload = JsonSerializer.Serialize(new RecipeUpdateRequest(recipeId, container.Name), PullJsonContext.Default.RecipeUpdateRequest),
            Summary = L.T($"Update über {label} ({container.ComposeProject})", $"Update via {label} ({container.ComposeProject})"),
        };
        db.Jobs.Add(job);
        audit.Add("job.created", $"ContainerUpdate via recipe {recipeId}, project {container.ComposeProject} ({container.Name}) for {host.Name}",
            siteId: host.SiteId, hostId: host.Id);
        if (await JobPlanner.SaveAsync(db, ct) is { } refused)
        {
            return Results.Problem(refused, statusCode: StatusCodes.Status409Conflict);
        }

        return Results.Ok(new { job.Id });
    }

    public const string RecipePolicyKey = "allowUpdateRecipes";

    /// <summary>Rezept-Auftrag eines Container-Jobs (Payload); null = generisches pull/up.</summary>
    public static RecipeUpdateRequest? RecipeOf(PatchJob job)
    {
        if (job.Type != JobType.ContainerUpdate || string.IsNullOrEmpty(job.Payload))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(job.Payload, PullJsonContext.Default.RecipeUpdateRequest);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Container neu prüfen: Images sofort bei der Registry abfragen, Agent meldet seine Container beim nächsten Abruf.</summary>
    /// <summary>"Jetzt prüfen" am Distro-Upgrade-Check: der Agent soll die Bereitschaft beim nächsten Abruf neu melden.</summary>
    private static async Task<IResult> RecheckRelease(Guid id, AppDbContext db, FeatureFlags features, CancellationToken ct)
    {
        if (!features.IsOn(Feature.ReleaseReadiness))
        {
            return Results.BadRequest(new { error = L.T("Der Schalter „Upgrade-Bereitschaft“ ist aus.", "The \"Upgrade readiness\" switch is off.") });
        }

        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        host.ReleaseCheckRequestedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <param name="Queued">Hosts, die beim nächsten Abruf prüfen.</param>
    /// <param name="Skipped">Linux-Hosts, deren Agent den Check nicht kann (zu alt, Modul abgeschaltet, nie gemeldet).</param>
    /// <param name="Offline">Von den angefragten gerade nicht erreichbar: sie prüfen, sobald sie sich wieder melden.</param>
    public sealed record BulkReleaseCheckDto(int Queued, int Skipped, int Offline);

    /// <summary>
    /// "Alle Linux-Hosts jetzt prüfen" (Berichte → Distro-Upgrade): setzt die Marke bei jedem Linux-Host, dessen Agent
    /// release.check beherrscht. Der Check selbst läuft beim nächsten Abruf des Agents und liest nur.
    /// </summary>
    private static async Task<IResult> RecheckAllReleases(Guid? siteId, AppDbContext db, AuditLog audit, FeatureFlags features, AIOPatcherOptions options, CancellationToken ct)
    {
        if (!features.IsOn(Feature.ReleaseReadiness))
        {
            return Results.BadRequest(new { error = L.T("Der Schalter „Upgrade-Bereitschaft“ ist aus.", "The \"Upgrade readiness\" switch is off.") });
        }

        var now = DateTime.UtcNow;
        var onlineSince = now - options.OfflineAfter;
        var hosts = await db.Hosts
            .Where(h => !h.IsRevoked && h.OsFamily == OsFamily.Linux && (siteId == null || h.SiteId == siteId))
            .ToListAsync(ct);
        var queued = 0;
        var skipped = 0;
        var offline = 0;
        foreach (var host in hosts)
        {
            if (!ReleaseServerModule.CanCheck(host))
            {
                skipped++;
                continue;
            }

            host.ReleaseCheckRequestedAt = now;
            queued++;
            if (host.LastSeenAt is null || host.LastSeenAt < onlineSince)
            {
                offline++;
            }
        }

        if (queued > 0)
        {
            audit.Add("release.check.requested", $"{queued} hosts");
            await db.SaveChangesAsync(ct);
        }

        return Results.Ok(new BulkReleaseCheckDto(queued, skipped, offline));
    }

    private static async Task<IResult> RecheckContainers(Guid id, AppDbContext db, IServiceProvider services, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        host.ContainersRequestedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        if (services.GetServices<IHostedService>().OfType<ContainerUpdateService>().FirstOrDefault() is { } checker)
        {
            await checker.RecheckHostAsync(db, id, DateTime.UtcNow, ct);
        }

        return Results.NoContent();
    }

    /// <summary>Hinweis "nach dem Neustart fehlt …" ausblenden (z. B. Dienst absichtlich entfernt). Der nächste Neustart prüft neu.</summary>
    private static async Task<IResult> DismissRebootCheck(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        if (RebootCheck.Result(host) is { } result)
        {
            host.RebootCheck = null;
            audit.Add("host.rebootcheck.dismissed", $"{host.Name}: {string.Join(", ", result.Missing.Select(m => m.Name).Take(20))}", siteId: host.SiteId, hostId: host.Id);
            await db.SaveChangesAsync(ct);
        }

        return Results.NoContent();
    }

    public static async Task<List<ContainerDto>> ContainersAsync(AppDbContext db, Guid hostId, CancellationToken ct, FeatureFlags? features = null)
    {
        var containers = await db.Containers.Where(c => c.HostId == hostId).OrderBy(c => c.Name).ToListAsync(ct);
        // Ältere Agents melden keine Compose-Herkunft und können nicht aktualisieren
        var host = await db.Hosts.AsNoTracking().FirstOrDefaultAsync(h => h.Id == hostId, ct);
        var state = await ContainerUpdateState.LoadAsync(db, containers, ct);
        var agentCan = state.AgentCan(hostId);
        var agentReadsPackages = host is not null && ModuleJson.Supports(host, AgentModules.Docker, ModuleActions.Packages);

        // Lücken je Image (relevante: KEV oder EPSS ab 5 %)
        var imageIds = containers.Select(c => c.ImageId).OfType<string>().Distinct().ToList();
        var sets = await db.ImagePackageSets.AsNoTracking().Where(s => imageIds.Contains(s.ImageId))
            .Select(s => new { s.ImageId, s.OsId, s.OsVersion, s.Ecosystem, s.PackageCount, s.ScannedAt, s.Error })
            .ToDictionaryAsync(s => s.ImageId, ct);
        var vulns = (await db.ImageVulnerabilities.AsNoTracking().Where(v => imageIds.Contains(v.ImageId))
                .GroupJoin(db.CveInfos, v => v.CveId, c => c.Id, (v, c) => new { v.ImageId, v.CveId, Info = c })
                .SelectMany(x => x.Info.DefaultIfEmpty(), (x, c) => new { x.ImageId, x.CveId, IsKev = c != null && c.IsKev, Epss = c == null ? null : c.Epss })
                .ToListAsync(ct))
            .GroupBy(v => v.ImageId)
            .ToDictionary(g => g.Key, g => g.DistinctBy(v => v.CveId).ToList());
        var cveOn = features?.IsOn(Feature.CveLookup) ?? true;

        ContainerVulnsDto Vulns(ContainerInfo c)
        {
            if (!cveOn)
            {
                return new ContainerVulnsDto("off", 0, 0, null, null, 0, null, null);
            }

            if (c.ImageId is null || !sets.TryGetValue(c.ImageId, out var set))
            {
                return new ContainerVulnsDto(agentReadsPackages ? "pending" : "agent", 0, 0, null, null, 0, null, null);
            }

            var os = set.OsId is null ? null : $"{set.OsId} {set.OsVersion}".Trim();
            if (set.Ecosystem is null || set.PackageCount == 0)
            {
                return new ContainerVulnsDto("unsupported", 0, 0, null, os, set.PackageCount, null,
                    set.Error ?? L.T($"Für {os ?? "dieses Image"} gibt es keinen CVE-Abgleich (unterstützt: Debian, Ubuntu, Alpine).",
                        $"No CVE matching for {os ?? "this image"} (supported: Debian, Ubuntu, Alpine)."));
            }

            if (set.ScannedAt is null)
            {
                return new ContainerVulnsDto("pending", 0, 0, null, os, set.PackageCount, null, null);
            }

            var list = vulns.GetValueOrDefault(c.ImageId) ?? [];
            return new ContainerVulnsDto("ok", list.Count, list.Count(v => v.IsKev), list.Max(v => v.Epss), os, set.PackageCount, set.ScannedAt, null);
        }

        ContainerRecipeDto? Recipe(ContainerInfo c)
        {
            if (c.UpdateRecipe is not { } id)
            {
                return null;
            }

            // Unbekannt (Agent neuer als Server): Id statt Name anzeigen
            var recipe = UpdateRecipeCatalog.Find(id);
            return new ContainerRecipeDto(id, recipe?.Name ?? id, recipe?.App ?? id, recipe?.Docs, recipe?.NoteFor(L.Language), c.UpdateRecipeAllowed,
                c.UpdateRecipeVersion, c.UpdateRecipeAvailable, c.UpdateRecipeCheckedAt, c.UpdateRecipeError);
        }

        var failedUpdates = await FailedContainerUpdatesAsync(db, hostId, containers, state, ct);
        return containers.Select(c =>
        {
            var check = state.Check(c);
            var stack = state.Stack(c);
            return new ContainerDto(c.Name, c.Image, c.State, state.IsAgentUpdate(c), check?.CheckedAt, check?.Error, c.Reference is null && !c.LocalImage, c.SeenAt,
                c.ComposeProject is null ? null : $"{c.ComposeProject}/{c.ComposeService}", agentCan || stack is not null ? c.UpdateBlocker : "agent",
                c.ExitCode, c.StartedAt, c.FinishedAt, c.Health, c.RestartPolicy, c.LocalImage, c.BaseImage, Vulns(c), Recipe(c), c.ComposeFiles,
                state.HasNewImage(c), state.Cleanup(c),
                stack is null ? null : new ContainerPortainerDto(stack.IntegrationId, stack.Stack.Id, stack.Name, stack.Portainer, stack.Stack.Git, stack.Stack.GitRef,
                    stack.Containers.Count, stack.Blocker),
                stack is null && failedUpdates.TryGetValue(StackKey(c), out var failed) ? failed : null, // Portainer-Stacks haben eigene Jobs
                state.Protections.Of(c));
        }).ToList();
    }

    /// <summary>Was zusammen aktualisiert wird: das Compose-Projekt, sonst der einzelne Container.</summary>
    private static (string? Project, string? Name) StackKey(ContainerInfo c) => c.ComposeProject is { } project ? (project, null) : (null, c.Name);

    /// <summary>
    /// Stacks, deren letzter Update-Job gescheitert ist, mit dem Job. Wie bei Portainer zählt nur der jüngste; abgehakte
    /// (Startseite: "Als gesehen") erinnern niemanden mehr. Erledigt hat es sich auch, wenn der ganze Stack inzwischen auf dem
    /// Stand der Registry ist (z. B. von Hand aktualisiert, oder nur ein anderer Stack desselben Jobs ist gescheitert).
    /// </summary>
    private static async Task<Dictionary<(string? Project, string? Name), Guid>> FailedContainerUpdatesAsync(AppDbContext db, Guid hostId,
        IReadOnlyCollection<ContainerInfo> containers, ContainerUpdateState state, CancellationToken ct)
    {
        var settled = containers.GroupBy(StackKey).Where(g => g.Any(Compared) && !g.Any(Open)).Select(g => g.Key).ToHashSet();
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.HostId == hostId && j.Type == JobType.ContainerUpdate && j.Packages != null && j.FinishedAt != null
                        && (j.Status == JobStatus.Succeeded || j.Status == JobStatus.SucceededWithErrors || j.Status == JobStatus.Failed || j.Status == JobStatus.Rejected))
            .OrderByDescending(j => j.FinishedAt).Take(50)
            .Select(j => new { j.Id, j.Status, j.Packages, j.AcknowledgedAt })
            .ToListAsync(ct);
        var keys = containers.GroupBy(c => c.Name).ToDictionary(g => g.Key, g => StackKey(g.First()));
        var seen = new HashSet<(string?, string?)>();
        var failed = new Dictionary<(string? Project, string? Name), Guid>();
        foreach (var job in jobs)
        {
            var stacks = job.Packages!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(keys.ContainsKey).Select(n => keys[n]);
            foreach (var key in stacks.Distinct().ToList())
            {
                if (seen.Add(key) && job.Status is JobStatus.Failed or JobStatus.Rejected && job.AcknowledgedAt is null && !settled.Contains(key))
                {
                    failed.TryAdd(key, job.Id);
                }
            }
        }

        return failed;

        // Nur was sich vergleichen lässt, kann sich erledigt haben; ohne Antwort der Registry bleibt der Hinweis stehen
        bool Compared(ContainerInfo c) => c.UpdateRecipe is not null ? c.UpdateRecipeCheckedAt is not null : c.LocalDigest is not null && state.Remote(c) is not null;
        bool Open(ContainerInfo c) => c.UpdateRecipe is not null ? c.UpdateRecipeAvailable is not null : state.HasNewImage(c);
    }

    /// <summary>Relevante Lücken im Image eines Containers (KEV oder EPSS ab 5 %), schlimmste zuerst.</summary>
    private static async Task<IResult> ContainerVulnerabilities(Guid id, string name, AppDbContext db, CveService cves, CancellationToken ct)
    {
        var container = await db.Containers.AsNoTracking().FirstOrDefaultAsync(c => c.HostId == id && c.Name == name, ct);
        if (container is null)
        {
            return Results.NotFound();
        }

        var set = container.ImageId is null ? null : await db.ImagePackageSets.AsNoTracking().FirstOrDefaultAsync(s => s.ImageId == container.ImageId, ct);
        var rows = container.ImageId is null ? [] : await db.ImageVulnerabilities.AsNoTracking().Where(v => v.ImageId == container.ImageId).ToListAsync(ct);
        var ids = rows.Select(r => r.CveId).Distinct().ToList();
        var infos = await db.CveInfos.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        var binaries = set is null ? [] : CveService.BinaryNames(set);
        var unimportant = await DebianTracker.UnimportantAsync(db, ids, ct);
        var items = rows
            .Select(r =>
            {
                var info = infos.GetValueOrDefault(r.CveId);
                var epss = info?.Epss is { } e ? (e, info.EpssPercentile) : cves.EpssOf(r.CveId) is { } x ? ((double)x.Epss, (double?)x.Percentile) : ((double?)null, (double?)null);
                return new ContainerVulnDto(r.CveId, r.Package, r.InstalledVersion, info?.IsKev == true, info?.KevName, epss.Item1, epss.Item2, Installed(r.Package),
                    unimportant.Contains((r.Package, r.CveId)));
            })
            .OrderByDescending(v => v.IsKev).ThenBy(v => v.Unimportant).ThenByDescending(v => v.Epss ?? 0).ThenBy(v => v.Cve)
            .ToList();
        return Results.Ok(new ContainerVulnListDto(container.Name, container.Image, set?.OsId is null ? null : $"{set.OsId} {set.OsVersion}".Trim(),
            set?.PackageCount ?? 0, set?.ScannedAt, items));

        // "apache2" sagt niemandem etwas, "apache2-utils" schon: hoechstens drei Namen, der Rest als Anzahl.
        string? Installed(string source)
        {
            if (binaries.GetValueOrDefault(source) is not { Count: > 0 } names || (names.Count == 1 && names[0].Equals(source, StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            return string.Join(", ", names.Take(3)) + (names.Count > 3 ? $" +{names.Count - 3}" : "");
        }
    }

    /// <summary>
    /// Hosts einem Plan zuordnen: aus den anderen Plänen seiner Art nehmen (nur ausgewählte Mitgliedschaft) und in die
    /// gewünschte bzw. erste Gruppe dieses Plans legen. Ohne PlanId verlassen sie alle Pläne, auch Container- und reaktive.
    /// (Öffentlich für Tests.)
    /// </summary>
    public static async Task<IResult> AssignPlanAsync(Guid[] hostIds, Guid? planId, Guid? groupId, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        if (hostIds.Length is 0 or > JobPlanner.MaxHostsPerRequest)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["hostIds"] = [L.T($"1 bis {JobPlanner.MaxHostsPerRequest} Hosts auswählen.", $"Select 1 to {JobPlanner.MaxHostsPerRequest} hosts.")] });
        }

        RunbookWave? group = null;
        Runbook? plan = null;
        if (planId is not null)
        {
            plan = await db.Runbooks.Include(r => r.Waves).SingleOrDefaultAsync(r => r.Id == planId, ct);
            group = plan?.Waves.OrderBy(w => w.Order).FirstOrDefault(w => groupId is null || w.Id == groupId);
            if (plan is null || group is null)
            {
                return Results.NotFound();
            }
        }

        var hosts = await db.Hosts.Where(h => hostIds.Contains(h.Id)).ToListAsync(ct);
        if (hosts.Count == 0)
        {
            return Results.NotFound();
        }

        var ids = hosts.Select(h => h.Id).ToList();
        var leave = db.RunbookWaveHosts.Where(m => ids.Contains(m.HostId));
        if (plan is not null)
        {
            // Reaktive Pläne stehen für sich: nur die Gruppe im selben Plan wechseln
            leave = plan.Reactive
                ? leave.Where(m => m.Wave!.RunbookId == plan.Id)
                : leave.Where(m => m.Wave!.Runbook!.Target == plan.Target && !m.Wave.Runbook.Reactive);
        }

        db.RunbookWaveHosts.RemoveRange(await leave.ToListAsync(ct));
        if (group is not null)
        {
            db.RunbookWaveHosts.AddRange(ids.Select(id => new RunbookWaveHost { WaveId = group.Id, HostId = id }));
        }

        foreach (var host in hosts)
        {
            // Entfernen gilt für alle Pläne, auch über Regeln und "alle übrigen"; Zuordnen zum normalen Patch-Plan hebt das wieder auf
            if (plan is null or { Target: PlanTarget.System, Reactive: false })
            {
                host.PlanExcluded = plan is null;
            }

            audit.Add("patch-plan.assigned", group is null ? $"{host.Name}: removed from all patch plans (rules included)" : $"{host.Name}: plan group {group.Name}", siteId: host.SiteId, hostId: host.Id);
        }

        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>"Wieder automatisch zuordnen": Ausnahme aufheben, danach gelten Regeln und "alle übrigen" wieder.</summary>
    public static async Task<IResult> IncludeInPlansAsync(Guid[] hostIds, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        if (hostIds.Length is 0 or > JobPlanner.MaxHostsPerRequest)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["hostIds"] = [L.T($"1 bis {JobPlanner.MaxHostsPerRequest} Hosts auswählen.", $"Select 1 to {JobPlanner.MaxHostsPerRequest} hosts.")] });
        }

        var hosts = await db.Hosts.Where(h => hostIds.Contains(h.Id) && h.PlanExcluded).ToListAsync(ct);
        foreach (var host in hosts)
        {
            host.PlanExcluded = false;
            audit.Add("patch-plan.included", $"{host.Name}: rules and \"all others\" apply again", siteId: host.SiteId, hostId: host.Id);
        }

        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RevokeHost(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        host.IsRevoked = true;
        audit.Add("host.revoked", host.Name, siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> DeleteHost(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.FindAsync([id], ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        // Mit dem Datensatz verschwindet auch die Zertifikats-Identität: der Agent kommt nicht mehr rein.
        db.Hosts.Remove(host);
        audit.Add("host.deleted", host.Name, siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    private static async Task<IResult> GetEnrollmentTokens(Guid? siteId, AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var query = db.EnrollmentTokens.Where(t => t.UsedAt == null && t.ExpiresAt > now);
        if (siteId is not null)
        {
            query = query.Where(t => t.SiteId == siteId);
        }

        return Results.Ok(await query.OrderByDescending(t => t.CreatedAt)
            .Select(t => new EnrollmentTokenDto(t.Id, t.SiteId, t.Label, t.CreatedAt, t.ExpiresAt))
            .ToListAsync(ct));
    }

    /// <summary>„Host hinzufügen“ fragt das in Ruhe ab, solange das Fenster offen ist: hat der Host den Befehl ausgeführt?</summary>
    private static async Task<IResult> EnrollmentState(Guid id, AppDbContext db, CancellationToken ct)
    {
        var token = await db.EnrollmentTokens.AsNoTracking().SingleOrDefaultAsync(t => t.Id == id, ct);
        if (token is null)
        {
            return Results.NotFound();
        }

        var host = token.UsedByHostId is { } hostId
            ? await db.Hosts.AsNoTracking().Where(h => h.Id == hostId)
                .Select(h => new { h.Id, h.Name, h.LastSeenAt })
                .SingleOrDefaultAsync(ct)
            : null;
        return Results.Ok(new EnrollmentStateDto(host?.Id, host?.Name, host?.LastSeenAt is not null, token.UsedAt is null && token.ExpiresAt <= DateTime.UtcNow));
    }

    private static async Task<IResult> CreateEnrollmentToken(
        CreateEnrollmentTokenRequest request,
        AppDbContext db,
        AIOPatcherOptions options,
        CertificateAuthority ca,
        AgentDownloads downloads,
        AuditLog audit,
        PublicAccess publicAccess,
        CancellationToken ct)
    {
        var site = await db.Sites.FindAsync([request.SiteId], ct);
        if (site is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["siteId"] = [L.T("Site existiert nicht.", "Site does not exist.")] });
        }

        // Kurz genug zum Abtippen ist nicht nötig (Copy & Paste), lang genug gegen Raten: 160 Bit.
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(20)).ToLowerInvariant();
        var entity = new EnrollmentToken
        {
            SiteId = site.Id,
            Label = string.IsNullOrWhiteSpace(request.Label) ? null : request.Label.Trim()[..Math.Min(request.Label.Trim().Length, 100)],
            TokenHash = AgentEndpoints.HashEnrollmentToken(token),
            ExpiresAt = DateTime.UtcNow.AddMinutes(options.EnrollmentTokenLifetimeMinutes),
        };
        db.EnrollmentTokens.Add(entity);
        audit.Add("enrollment-token.created", entity.Label, siteId: site.Id);
        await db.SaveChangesAsync(ct);

        var windowsScript = AgentDownloads.FindScript("install.ps1");
        var linuxScript = AgentDownloads.FindScript("install.sh");
        // Für Hosts außerhalb: Über den Reverse Proxy prüft der Host Skript und Agent gegen diese Werte (nicht gegen TLS)
        var agentHashes = string.Join(',', AgentDownloads.RuntimeIds
            .Select(rid => downloads.Find(rid) is { } file ? $"{rid}={downloads.Sha256(file).ToUpperInvariant()}" : null)
            .OfType<string>());
        return Results.Ok(new EnrollmentTokenCreatedDto(
            entity.Id, token, entity.ExpiresAt, options.AgentApiUrl, ca.RootFingerprintSha256,
            windowsScript is null ? null : downloads.Sha256(windowsScript).ToUpperInvariant(),
            publicAccess.AgentUrl,
            linuxScript is null ? null : downloads.Sha256(linuxScript).ToUpperInvariant(),
            agentHashes.Length == 0 ? null : agentHashes));
    }

    private static async Task<IResult> DeleteEnrollmentToken(Guid id, AppDbContext db, AuditLog audit, CancellationToken ct)
    {
        var token = await db.EnrollmentTokens.FindAsync([id], ct);
        if (token is null)
        {
            return Results.NotFound();
        }

        db.EnrollmentTokens.Remove(token);
        audit.Add("enrollment-token.deleted", token.Label, siteId: token.SiteId);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
