using System.Security.Claims;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Security;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

/// <summary>
/// Inventar → OS-Inventar: Betriebssystem, Version, Kernel und der letzte Stand der Release-Prüfung für alle Hosts
/// einer Site, dazu die Schnellaktionen Snapshot (Proxmox VE / Hetzner) und Backup prüfen. Die Liste selbst ist rein
/// lesend. Nur eine Aktion greift ein: das Release-Upgrade (<see cref="StartUpgrade"/>), und das erst nach einem
/// Snapshot, den dieser Server vorher anlegt und abwartet.
/// </summary>
public static class OsInventoryEndpoints
{
    /// <summary>Gründe, warum eine Schnellaktion nicht geht (Text dazu steht im Dashboard).</summary>
    public static class QuickActionReasons
    {
        /// <summary>Funktionsschalter aus (Einstellungen → Funktionen &amp; Sicherheit).</summary>
        public const string FeatureOff = "featureOff";

        /// <summary>Host gehört zu keiner VM bzw. zu keinem Server (oder die Verbindung ist abgeschaltet).</summary>
        public const string NoMapping = "noMapping";

        /// <summary>Die Verbindung kann das nicht (z. B. OPNsense, Portainer, Proxmox Backup Server).</summary>
        public const string Unsupported = "unsupported";

        /// <summary>Schalter „Test-Snapshots“ aus: ohne Snapshot kein Upgrade.</summary>
        public const string SnapshotOff = "snapshotOff";

        /// <summary>Der Agent dieses Hosts kann release.upgrade noch nicht.</summary>
        public const string Agent = "agent";

        /// <summary>policy.json des Hosts verbietet es (allowReleaseUpgrade).</summary>
        public const string Policy = "policy";

        /// <summary>Noch nie geprüft oder kein nächstes Release.</summary>
        public const string NotReady = "notReady";

        /// <summary>Mindestens ein Blocker steht im Weg.</summary>
        public const string Blockers = "blockers";

        /// <summary>Für diesen Weg (Proxmox, unbekannt) führt AIOPatcher kein Upgrade aus.</summary>
        public const string Method = "method";

        /// <summary>Für diesen Host läuft oder wartet schon ein Job.</summary>
        public const string Busy = "busy";
    }

    /// <param name="Reason">Warum es nicht geht (<see cref="QuickActionReasons"/>); null = die Aktion geht.</param>
    /// <param name="Integration">Name der Verbindung, für den Tooltip ("pve · VM 131").</param>
    public sealed record QuickActionDto(bool Available, string? Reason, string? Integration, string? Machine);

    /// <summary>Letzter Probelauf des Hosts, auf das Nötige gekürzt (siehe <see cref="ReleasePreviewReport"/>).</summary>
    /// <param name="Blocking">Fremdquellen, die auf dem alten Release stehen bleiben und den Upgrade aufhalten.</param>
    /// <param name="BlockingReady">Davon die, deren Adresse das neue Release schon anbietet: umstellen genügt.</param>
    public sealed record PreviewDto(
        DateTime CheckedAt, string? TargetName, bool Ran, string? Problem,
        int Upgraded, int Installed, int Removed, int KeptBack, long DownloadBytes, long DiskBytes,
        IReadOnlyList<string> RemovedPackages, IReadOnlyList<ReleasePreviewSource> Blocking, int BlockingReady,
        IReadOnlyList<string> Problems);

    /// <param name="Kernel">Laufender Kernel, wie der Agent ihn gemeldet hat.</param>
    /// <param name="CanCheck">Agent kann release.check (Linux, Modul gemeldet und nicht abgeschaltet).</param>
    /// <param name="PreviewAction">Darf der Host einen Probelauf starten (und wenn nicht, warum nicht)?</param>
    /// <param name="Preview">Ergebnis des letzten Probelaufs; null = noch keiner gelaufen.</param>
    /// <param name="Support">Sicherheitsunterstützung des laufenden Releases; null = kein Datum bekannt.</param>
    public sealed record OsInventoryRow(
        Guid HostId, string Host, string Site, OsFamily OsFamily, string Os, string? OsVersion, string? Kernel, string Status,
        string? Codename, string? VersionId, string? TargetName, string Method, bool UpgradeAvailable, int Blockers, int Warnings,
        DateTime? CheckedAt, bool TargetIsPrerelease, bool CanCheck,
        IReadOnlyList<ReportEndpoints.ReleaseFindingRow> Findings,
        QuickActionDto Snapshot, QuickActionDto Backup, QuickActionDto Upgrade, QuickActionDto PreviewAction, PreviewDto? Preview,
        SupportStatus? Support);

    /// <param name="Linux">Hosts, für die es überhaupt eine Release-Prüfung gibt.</param>
    /// <param name="Unsupported">Hosts auf einem Release, für das es keine Sicherheitsupdates mehr gibt.</param>
    /// <param name="SupportEnding">Hosts, deren Unterstützung in weniger als einem halben Jahr endet.</param>
    public sealed record OsInventorySummary(int Hosts, int Linux, int Checked, int Unchecked, int UpgradeAvailable, int Ready, int Blocked,
        int Unsupported = 0, int SupportEnding = 0);

    /// <param name="ReleaseChecks">Schalter „Upgrade-Bereitschaft“ an; sonst bleiben die Release-Spalten leer.</param>
    public sealed record OsInventoryDto(DateTime GeneratedAt, Guid? SiteId, string? SiteName, bool ReleaseChecks, string Channel,
        OsInventorySummary Summary, IReadOnlyList<OsInventoryRow> Hosts);

    /// <param name="Name">Name des Snapshots beim Hypervisor (aiop_JJJJMMTT_hhmmss).</param>
    public sealed record SnapshotStartedDto(string Name, string Host);

    /// <param name="ByAioPatcher">Von AIOPatcher angelegt; die anderen stehen nur zur Kenntnis mit da.</param>
    public sealed record SnapshotRow(string Name, DateTime? CreatedAt, string? Description, long? SizeBytes, bool ByAioPatcher);

    /// <param name="CanRollback">Schalter „Auf Snapshot zurückrollen“ an (zusätzlich braucht es einen Admin).</param>
    /// <param name="Rebuild">Beim Zurückrollen wird die Maschine aus dem Image neu aufgesetzt (Hetzner Cloud).</param>
    public sealed record SnapshotListDto(string Host, string? Integration, string? Machine, bool CanRollback, bool Rebuild,
        IReadOnlyList<SnapshotRow> Snapshots);

    /// <param name="Started">Läuft die Maschine danach wieder? Sonst muss jemand sie selbst starten.</param>
    public sealed record RollbackStartedDto(string Name, bool Started);

    /// <summary>Bestätigung aus dem Dialog: das Ziel-Release, das dort gestanden hat.</summary>
    /// <param name="Target">Muss zum gespeicherten Ziel passen, sonst bricht der Server ab (die Seite war veraltet).</param>
    public sealed record StartUpgradeRequest(string Target);

    /// <param name="Snapshot">Name des Snapshots, der vor dem Upgrade angelegt wurde.</param>
    public sealed record UpgradeStartedDto(Guid JobId, string Snapshot, string Target);

    public static void MapOsInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/os-inventory", async (Guid? siteId, AppDbContext db, AIOPatcherOptions options, FeatureFlags features, ScanSchedule schedule, CancellationToken ct) =>
            Results.Ok(await BuildAsync(db, options, features, siteId, schedule.ReleaseChannel, ct)));
        api.MapPost("/hosts/{id:guid}/snapshot", Snapshot).RequireAuthorization(UserAccounts.OperatorPolicy);

        // Probelauf: rechnet nur, ändert nichts – deshalb dieselbe Berechtigung wie "Jetzt prüfen".
        api.MapPost("/hosts/{id:guid}/release-preview", StartPreview).RequireAuthorization(UserAccounts.OperatorPolicy);

        api.MapGet("/hosts/{id:guid}/snapshots", ListSnapshots).RequireAuthorization(UserAccounts.OperatorPolicy);
        api.MapDelete("/hosts/{id:guid}/snapshots/{name}", DeleteSnapshot).RequireAuthorization(UserAccounts.OperatorPolicy);

        // Der Weg zurück: nicht umkehrbar, deshalb nur Admins und nur mit eigenem Schalter.
        api.MapPost("/hosts/{id:guid}/snapshots/{name}/rollback", Rollback).RequireAuthorization(UserAccounts.AdminPolicy);

        // Die riskanteste Aktion des Werkzeugs: nur Admins, und nur Host für Host.
        api.MapPost("/hosts/{id:guid}/release-upgrade", StartUpgrade).RequireAuthorization(UserAccounts.AdminPolicy);
    }

    /// <summary>
    /// Ein Eintrag je Host (jedes Betriebssystem), mit dem letzten gespeicherten Ergebnis der Release-Prüfung. Oben
    /// steht, was Arbeit macht: ohne Sicherheitsunterstützung, dann Blocker, dann bereit, dann neuestes Release,
    /// dann nie geprüft, dann ohne Prüfung.
    /// </summary>
    /// <param name="today">Stichtag für das Support-Ende; null = heute (setzen nur Tests, damit sie nicht mit der Zeit kippen).</param>
    public static async Task<OsInventoryDto> BuildAsync(AppDbContext db, AIOPatcherOptions options, FeatureFlags features, Guid? siteId, string channel, CancellationToken ct,
        DateOnly? today = null)
    {
        var now = DateTime.UtcNow;
        channel = ReleaseChannels.Normalize(channel);
        var siteName = siteId is null ? null : await db.Sites.Where(s => s.Id == siteId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        var releaseChecks = features.IsOn(Feature.ReleaseReadiness);
        var snapshots = features.IsOn(Feature.SnapshotTests);
        var onlineSince = now - options.OfflineAfter;

        var hosts = await db.Hosts.AsNoTracking()
            .Include(h => h.Site)
            .Include(h => h.Integration)
            .Where(h => !h.IsRevoked && (siteId == null || h.SiteId == siteId))
            .ToListAsync(ct);
        var stored = releaseChecks
            ? await db.ReleaseReadiness.AsNoTracking().ToDictionaryAsync(r => r.HostId, ct)
            : [];
        var upgrades = features.IsOn(Feature.ReleaseUpgrades);
        var busy = (await db.Jobs.AsNoTracking()
            .Where(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running)
            .Select(j => j.HostId).Distinct().ToListAsync(ct)).ToHashSet();

        var rows = hosts
            .Select(h =>
            {
                var canCheck = releaseChecks && ReleaseServerModule.CanCheck(h);
                var row = stored.GetValueOrDefault(h.Id);
                var report = ReleaseServerModule.Parse(row, channel);
                var status = h.LastSeenAt is null ? "Pending" : h.LastSeenAt >= onlineSince ? "Online" : "Offline";
                var snapshot = QuickAction(h, snapshots);
                var backup = QuickAction(h, feature: true);
                var upgrade = UpgradeAction(h, report, upgrades, snapshots, snapshot, busy.Contains(h.Id));

                // Support-Ende hängt nicht an der Release-Prüfung: Es steht auch für Hosts da, die noch nie geprüft
                // wurden (der Codename aus der Prüfung macht die Zuordnung nur genauer).
                var support = DistroSupport.Status(h.OsName, report?.VersionId ?? h.OsVersion, report?.Codename ?? row?.Codename, today ?? DateOnly.FromDateTime(now));
                return new OsInventoryRow(h.Id, h.Name, h.Site!.Name, h.OsFamily, h.OsName ?? h.OsFamily.ToString(), h.OsVersion, h.KernelVersion, status,
                    report?.Codename ?? row?.Codename, report?.VersionId ?? h.OsVersion, report?.TargetName ?? row?.TargetName,
                    report?.Method ?? row?.Method ?? ReleaseReadinessReport.Methods.None,
                    report?.UpgradeAvailable ?? row?.UpgradeAvailable ?? false, report?.Blockers ?? row?.Blockers ?? 0,
                    report?.Warnings ?? row?.Warnings ?? 0, row?.CheckedAt, report?.TargetIsPrerelease ?? false, canCheck,
                    report?.Findings.Select(x => new ReportEndpoints.ReleaseFindingRow(x.Code, x.Severity, x.Detail)).ToList() ?? [],
                    snapshot, backup, upgrade, PreviewAction(h, report, releaseChecks), Preview(ReleaseServerModule.ParsePreview(row)), support);
            })
            .OrderBy(Rank).ThenBy(r => r.Site).ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var linux = rows.Where(r => r.OsFamily == OsFamily.Linux).ToList();
        var summary = new OsInventorySummary(
            rows.Count,
            linux.Count,
            linux.Count(r => r.CheckedAt is not null),
            linux.Count(r => r.CheckedAt is null),
            linux.Count(r => r.UpgradeAvailable),
            linux.Count(r => r.UpgradeAvailable && r.Blockers == 0),
            linux.Count(r => r.UpgradeAvailable && r.Blockers > 0),
            rows.Count(r => r.Support?.State == SupportState.Ended),
            rows.Count(r => r.Support?.State == SupportState.EndingSoon));
        return new OsInventoryDto(now, siteId, siteName, releaseChecks, channel, summary, rows);

        // Ohne Sicherheitsupdates ganz nach oben: das drängt mehr als ein Blocker auf dem Weg zum nächsten Release.
        static int Rank(OsInventoryRow r) => r.Support?.State == SupportState.Ended ? -1
            : r.OsFamily != OsFamily.Linux ? 4
            : r.CheckedAt is null ? 3
            : !r.UpgradeAvailable ? 2
            : r.Blockers > 0 ? 0
            : 1;
    }

    /// <summary>
    /// Darf dieser Host einen Probelauf rechnen? Der Probelauf ändert nichts, deshalb hängt er nur am Schalter
    /// „Upgrade-Bereitschaft“, am Agent und daran, dass überhaupt ein nächstes Release ansteht – nicht am
    /// hochriskanten Upgrade-Schalter, nicht an einem Snapshot und nicht an der lokalen Freigabe. Genau so lässt sich
    /// vorher nachsehen, was passieren würde.
    /// </summary>
    private static QuickActionDto PreviewAction(ManagedHost host, ReleaseReadinessReport? report, bool releaseChecks)
    {
        if (!releaseChecks)
        {
            return new QuickActionDto(false, QuickActionReasons.FeatureOff, null, null);
        }

        if (host.OsFamily != OsFamily.Linux || report is not { UpgradeAvailable: true, TargetName: not null })
        {
            return new QuickActionDto(false, QuickActionReasons.NotReady, null, null);
        }

        // Nur der Debian-Weg lässt sich durchrechnen; do-release-upgrade kennt keinen Probelauf.
        if (report.Method != ReleaseReadinessReport.Methods.Apt)
        {
            return new QuickActionDto(false, QuickActionReasons.Method, null, null);
        }

        return ReleaseServerModule.CanPreview(host)
            ? new QuickActionDto(true, null, null, null)
            : new QuickActionDto(false, QuickActionReasons.Agent, null, null);
    }

    /// <summary>Probelauf für das Dashboard: die Zahlen und die Quellen, die jemand umstellen muss.</summary>
    private static PreviewDto? Preview(ReleasePreviewReport? preview) =>
        preview is null
            ? null
            : new PreviewDto(preview.CheckedAtUtc, preview.TargetName, preview.Ran, preview.Problem,
                preview.Upgraded, preview.Installed, preview.Removed, preview.KeptBack,
                preview.DownloadBytes, preview.DiskBytes, preview.RemovedPackages,
                preview.Blocking.ToList(), preview.BlockingReady, preview.Problems);

    /// <summary>Kann der Host das (Snapshot anlegen bzw. letztes Backup lesen), und wenn nicht: warum nicht?</summary>
    private static QuickActionDto QuickAction(ManagedHost host, bool feature)
    {
        if (!feature)
        {
            return new QuickActionDto(false, QuickActionReasons.FeatureOff, null, null);
        }

        if (host.Integration is not { Enabled: true } integration || string.IsNullOrEmpty(host.ExternalId))
        {
            return new QuickActionDto(false, QuickActionReasons.NoMapping, null, null);
        }

        // Snapshots und das letzte Backup einer Maschine kennen nur Proxmox VE und Hetzner Cloud.
        return integration.Type is IntegrationType.Proxmox or IntegrationType.HetznerCloud
            ? new QuickActionDto(true, null, integration.Name, host.ExternalId)
            : new QuickActionDto(false, QuickActionReasons.Unsupported, integration.Name, host.ExternalId);
    }

    /// <summary>
    /// Darf dieser Host sein Release-Upgrade starten? Die Reihenfolge der Gründe ist die Reihenfolge, in der jemand
    /// sie beheben würde: erst der Schalter, dann der Zustand des Hosts, dann Agent und lokale Freigabe, dann der
    /// Snapshot (ohne den es nicht losgeht) und zuletzt ein schon laufender Job.
    /// </summary>
    private static QuickActionDto UpgradeAction(ManagedHost host, ReleaseReadinessReport? report, bool feature, bool snapshots, QuickActionDto snapshot, bool busy)
    {
        var machine = snapshot.Machine;
        var integration = snapshot.Integration;
        QuickActionDto No(string reason) => new(false, reason, integration, machine);

        if (!feature)
        {
            return No(QuickActionReasons.FeatureOff);
        }

        if (host.OsFamily != OsFamily.Linux || report is not { UpgradeAvailable: true, TargetName: not null })
        {
            return No(QuickActionReasons.NotReady);
        }

        if (report.Method is not (ReleaseReadinessReport.Methods.Apt or ReleaseReadinessReport.Methods.DoReleaseUpgrade))
        {
            return No(QuickActionReasons.Method);
        }

        if (report.Blockers > 0)
        {
            return No(QuickActionReasons.Blockers);
        }

        if (!ModuleJson.Usable(host, AgentModules.Release) || !ModuleJson.Supports(host, AgentModules.Release, ModuleActions.Upgrade))
        {
            return No(QuickActionReasons.Agent);
        }

        // Ältere Agents melden den Schalter nicht (null): dann lässt der Server es zu und der Agent lehnt selbst ab.
        if (PolicyReport.Parse(host.ReportedPolicy)?.AllowReleaseUpgrade == false)
        {
            return No(QuickActionReasons.Policy);
        }

        if (!snapshots)
        {
            return No(QuickActionReasons.SnapshotOff);
        }

        if (!snapshot.Available)
        {
            return No(snapshot.Reason ?? QuickActionReasons.NoMapping);
        }

        return busy ? No(QuickActionReasons.Busy) : new QuickActionDto(true, null, integration, machine);
    }

    /// <summary>Meldung für eine abgelehnte Anfrage (der Dialog zeigt denselben Grund schon in seiner Sprache).</summary>
    private static string UpgradeProblem(string reason) => reason switch
    {
        QuickActionReasons.FeatureOff => FeatureFlags.DisabledMessage(Feature.ReleaseUpgrades),
        QuickActionReasons.NotReady => L.T("Für diesen Host steht kein nächstes Release an (oder er wurde noch nie geprüft).",
            "There is no next release for this host (or it has never been checked)."),
        QuickActionReasons.Method => L.T("Für diesen Weg führt AIOPatcher kein Release-Upgrade aus (z. B. Proxmox: eigener Pfad).",
            "AIOPatcher does not run a release upgrade for this path (Proxmox, for example, has its own)."),
        QuickActionReasons.Blockers => L.T("Es stehen noch Blocker im Weg; sie müssen erst weg.", "Blockers are still in the way; they have to go first."),
        QuickActionReasons.Agent => L.T("Der Agent auf diesem Host kann das noch nicht; er aktualisiert sich gleich selbst.",
            "The agent on this host cannot do this yet; it will update itself shortly."),
        QuickActionReasons.Policy => L.T("Auf dem Host nicht freigegeben. Dort einmal ausführen: sudo aiopatcher-agent policy set allowReleaseUpgrade true",
            "Not allowed on the host. Run there once: sudo aiopatcher-agent policy set allowReleaseUpgrade true"),
        QuickActionReasons.SnapshotOff => L.T("Ohne den Schalter „Test-Snapshots“ gibt es keinen Snapshot – und ohne Snapshot kein Release-Upgrade.",
            "Without the \"Test snapshots\" switch there is no snapshot - and without a snapshot there is no release upgrade."),
        QuickActionReasons.Unsupported => L.T("Diese Verbindung kann keine Snapshots; ohne Snapshot kein Release-Upgrade.",
            "This connection cannot take snapshots; without a snapshot there is no release upgrade."),
        QuickActionReasons.Busy => JobPlanner.HostBusy,
        _ => L.T("Der Host gehört zu keiner VM: ohne Snapshot kein Release-Upgrade.", "This host is not mapped to a VM: without a snapshot there is no release upgrade."),
    };

    /// <summary>Auftrag eines Upgrade-Jobs (Payload); null, wenn der Job keinen trägt.</summary>
    public static ReleaseUpgradeRequest? UpgradeOf(PatchJob job)
    {
        if (job.Type != JobType.ReleaseUpgrade || job.Payload is not { Length: > 0 } json)
        {
            return null;
        }

        try
        {
            return System.Text.Json.JsonSerializer.Deserialize(json, PullJsonContext.Default.ReleaseUpgradeRequest);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// „Probelauf“ anfordern: Der Agent rechnet beim nächsten Abruf durch, was das Upgrade täte (release.preview), und
    /// lässt den Host dabei unberührt. Hier entsteht kein Auftrag und kein Snapshot – nur eine Marke am Host, wie bei
    /// „Jetzt prüfen“. Das Ergebnis kommt mit der Antwort des Agents und steht dann im OS-Inventar.
    /// </summary>
    private static async Task<IResult> StartPreview(Guid id, AppDbContext db, FeatureFlags features, ScanSchedule schedule, CancellationToken ct)
    {
        var host = await db.Hosts.SingleOrDefaultAsync(h => h.Id == id, ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        var report = ReleaseServerModule.Parse(
            await db.ReleaseReadiness.AsNoTracking().FirstOrDefaultAsync(r => r.HostId == id, ct),
            ReleaseChannels.Normalize(schedule.ReleaseChannel));
        var action = PreviewAction(host, report, features.IsOn(Feature.ReleaseReadiness));
        if (!action.Available)
        {
            return Results.Problem(PreviewProblem(action.Reason!),
                statusCode: action.Reason == QuickActionReasons.FeatureOff ? StatusCodes.Status403Forbidden : StatusCodes.Status409Conflict);
        }

        host.ReleasePreviewRequestedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>Meldung für einen abgelehnten Probelauf.</summary>
    private static string PreviewProblem(string reason) => reason switch
    {
        QuickActionReasons.FeatureOff => FeatureFlags.DisabledMessage(Feature.ReleaseReadiness),
        QuickActionReasons.Method => L.T("Diesen Weg kann AIOPatcher nicht durchrechnen: Ubuntu geht über do-release-upgrade (das stellt die Quellen selbst um), Proxmox hat seinen eigenen Pfad.",
            "AIOPatcher cannot compute this path: Ubuntu goes through do-release-upgrade (which rewrites the sources itself), and Proxmox has its own."),
        QuickActionReasons.Agent => L.T("Der Agent auf diesem Host kann den Probelauf noch nicht; er aktualisiert sich gleich selbst.",
            "The agent on this host cannot do the dry run yet; it will update itself shortly."),
        _ => L.T("Für diesen Host steht kein nächstes Release an (oder er wurde noch nie geprüft).",
            "There is no next release for this host (or it has never been checked)."),
    };

    /// <summary>
    /// Release-Upgrade starten – die riskanteste Aktion des Werkzeugs, deshalb in dieser Reihenfolge: prüfen, ob es
    /// überhaupt gehen darf; prüfen, ob das Dashboard dasselbe Ziel meint wie der Server; Snapshot anlegen und auf ihn
    /// warten; erst dann den Job einstellen. Scheitert der Snapshot, entsteht kein Job. Der Agent prüft vor dem
    /// Eingriff noch einmal selbst.
    /// </summary>
    private static async Task<IResult> StartUpgrade(Guid id, StartUpgradeRequest request, ClaimsPrincipal user, AppDbContext db, FeatureFlags features,
        ScanSchedule schedule, VirtualizationProviderFactory providers, AuditLog audit, CancellationToken ct)
    {
        var host = await db.Hosts.Include(h => h.Integration).SingleOrDefaultAsync(h => h.Id == id, ct);
        if (host is null || host.IsRevoked)
        {
            return Results.NotFound();
        }

        var channel = ReleaseChannels.Normalize(schedule.ReleaseChannel);
        var report = ReleaseServerModule.Parse(await db.ReleaseReadiness.AsNoTracking().FirstOrDefaultAsync(r => r.HostId == id, ct), channel);
        var snapshots = features.IsOn(Feature.SnapshotTests);
        var busy = await db.Jobs.AnyAsync(j => j.HostId == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);
        var action = UpgradeAction(host, report, features.IsOn(Feature.ReleaseUpgrades), snapshots, QuickAction(host, snapshots), busy);
        if (!action.Available)
        {
            return Results.Problem(UpgradeProblem(action.Reason!),
                statusCode: action.Reason == QuickActionReasons.FeatureOff ? StatusCodes.Status403Forbidden : StatusCodes.Status409Conflict);
        }

        var target = report!.TargetName!;
        if (!target.Equals(request.Target?.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            return Results.Problem(L.T($"Das Ziel hat sich geändert: Es geht auf {target}, im Dialog stand {request.Target}. Seite neu laden und noch einmal ansehen.",
                $"The target changed: it would go to {target}, the dialog said {request.Target}. Reload the page and look again."),
                statusCode: StatusCodes.Status409Conflict);
        }

        if (providers.For(host.Integration!) is not { } provider)
        {
            return Results.Problem(UpgradeProblem(QuickActionReasons.Unsupported), statusCode: StatusCodes.Status409Conflict);
        }

        // Erzwungener Snapshot: Er muss fertig sein, bevor es einen Job gibt – nur so gibt es immer einen Weg zurück.
        var snapshot = SnapshotNames.For(DateTime.UtcNow);
        try
        {
            var task = await provider.StartSnapshotAsync(host.ExternalId!, snapshot, $"AIOPatcher before release upgrade to {target} ({host.Name})", ct);
            var state = await WaitForSnapshotAsync(provider, host.ExternalId!, task, ct);
            if (state.State != ProviderTaskState.Succeeded)
            {
                return Results.Problem(state.State == ProviderTaskState.Running
                    ? L.T($"Der Snapshot {snapshot} ist nach {SnapshotTimeout.TotalMinutes:0} Minuten noch nicht fertig. Es wurde kein Upgrade angestoßen; später noch einmal versuchen.",
                        $"Snapshot {snapshot} is not done after {SnapshotTimeout.TotalMinutes:0} minutes. No upgrade was started; try again later.")
                    : L.T($"Der Snapshot ist fehlgeschlagen: {state.Error} Ohne Snapshot gibt es kein Release-Upgrade.",
                        $"The snapshot failed: {state.Error} Without a snapshot there is no release upgrade."),
                    statusCode: StatusCodes.Status502BadGateway);
            }
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(L.T($"Der Snapshot ist fehlgeschlagen: {ex.Message} Ohne Snapshot gibt es kein Release-Upgrade.",
                $"The snapshot failed: {ex.Message} Without a snapshot there is no release upgrade."), statusCode: StatusCodes.Status502BadGateway);
        }

        var job = new PatchJob
        {
            HostId = id,
            Type = JobType.ReleaseUpgrade,
            Scope = PatchScope.All,
            RequestedBy = $"admin:{user.Identity?.Name}",
            Payload = System.Text.Json.JsonSerializer.Serialize(new ReleaseUpgradeRequest(target, report.Method, channel), PullJsonContext.Default.ReleaseUpgradeRequest),
            Summary = L.T($"Release-Upgrade auf {target} (Snapshot {snapshot})", $"Release upgrade to {target} (snapshot {snapshot})"),
        };
        db.Jobs.Add(job);
        audit.Add("release.upgrade", $"{host.Name}: {report.Codename ?? report.VersionId} → {target} ({report.Method}), snapshot {snapshot}",
            siteId: host.SiteId, hostId: host.Id);
        return !await JobPlanner.TrySaveAsync(db, ct)
            ? Results.Problem(JobPlanner.HostBusy, statusCode: StatusCodes.Status409Conflict)
            : Results.Ok(new UpgradeStartedDto(job.Id, snapshot, target));
    }

    /// <summary>So lange wartet der Server auf den Snapshot, bevor er die Anfrage aufgibt (ohne Job).</summary>
    private static readonly TimeSpan SnapshotTimeout = TimeSpan.FromMinutes(5);

    private static async Task<ProviderTaskStatus> WaitForSnapshotAsync(IVirtualizationProvider provider, string externalId, string task, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + SnapshotTimeout;
        while (true)
        {
            var status = await provider.GetTaskAsync(externalId, task, ct);
            if (status.State != ProviderTaskState.Running || DateTime.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
    }

    /// <summary>
    /// Snapshot jetzt anlegen (und behalten): der Knopf vor einem Release-Upgrade. Startet die Aufgabe beim Hypervisor
    /// und wartet nicht darauf – der Fortschritt steht in Proxmox bzw. bei Hetzner.
    /// </summary>
    private static async Task<IResult> Snapshot(Guid id, AppDbContext db, VirtualizationProviderFactory providers, AuditLog audit, FeatureFlags features, CancellationToken ct)
    {
        if (!features.IsOn(Feature.SnapshotTests))
        {
            return Results.BadRequest(new { error = FeatureFlags.DisabledMessage(Feature.SnapshotTests) });
        }

        var host = await db.Hosts.Include(h => h.Integration).SingleOrDefaultAsync(h => h.Id == id, ct);
        if (host is null)
        {
            return Results.NotFound();
        }

        if (host.Integration is not { Enabled: true } integration || string.IsNullOrEmpty(host.ExternalId))
        {
            return Results.BadRequest(new { error = L.T("Keine Proxmox-/Hetzner-Zuordnung für diesen Host.", "No Proxmox/Hetzner mapping for this host.") });
        }

        if (providers.For(integration) is not { } provider)
        {
            return Results.BadRequest(new { error = L.T("Diese Verbindung kann keine Snapshots.", "This connection cannot take snapshots.") });
        }

        var name = SnapshotNames.For(DateTime.UtcNow);
        try
        {
            await provider.StartSnapshotAsync(host.ExternalId, name, $"AIOPatcher manual ({host.Name})", ct);
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }

        audit.Add("host.snapshot", $"{host.Name}: {name}", siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new SnapshotStartedDto(name, host.Name));
    }

    /// <summary>
    /// Snapshots der Maschine dieses Hosts, der jüngste zuerst. Nur lesend; die Snapshots von AIOPatcher sind
    /// gekennzeichnet, die übrigen stehen zur Kenntnis mit da (sie belegen denselben Speicher).
    /// </summary>
    private static async Task<IResult> ListSnapshots(Guid id, AppDbContext db, VirtualizationProviderFactory providers, FeatureFlags features, CancellationToken ct)
    {
        var (host, provider, problem) = await ResolveAsync(id, db, providers, ct);
        if (problem is not null)
        {
            return problem;
        }

        try
        {
            var snapshots = await provider!.ListSnapshotsAsync(host!.ExternalId!, ct);
            return Results.Ok(new SnapshotListDto(host.Name, host.Integration!.Name, host.ExternalId,
                features.IsOn(Feature.SnapshotRollback), host.Integration.Type == IntegrationType.HetznerCloud,
                snapshots.Select(s => new SnapshotRow(s.Name, s.CreatedAt, s.Description, s.SizeBytes, s.ByAioPatcher)).ToList()));
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }
    }

    /// <summary>Einen Snapshot löschen: das Aufräumen nach einem Upgrade, das gut gegangen ist.</summary>
    private static async Task<IResult> DeleteSnapshot(Guid id, string name, AppDbContext db, VirtualizationProviderFactory providers,
        AuditLog audit, CancellationToken ct)
    {
        var (host, provider, problem) = await ResolveAsync(id, db, providers, ct);
        if (problem is not null)
        {
            return problem;
        }

        try
        {
            await provider!.DeleteSnapshotAsync(host!.ExternalId!, name, ct);
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }

        audit.Add("host.snapshot.delete", $"{host!.Name}: {name}", siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }

    /// <summary>
    /// Auf einen Snapshot zurückrollen – der Weg zurück, wenn ein Upgrade schiefgegangen ist, und die einzige Aktion
    /// hier, die Daten vernichtet: Alles, was seit dem Snapshot auf der Maschine passiert ist, ist danach weg.
    /// Deshalb eigener Schalter und nur Admins. Offene Aufträge dieses Hosts werden dabei beendet, sonst würde der
    /// zurückgerollte Host denselben Auftrag gleich wieder abholen, und der gespeicherte Release-Stand neu angefragt.
    /// </summary>
    private static async Task<IResult> Rollback(Guid id, string name, ClaimsPrincipal user, AppDbContext db, VirtualizationProviderFactory providers,
        FeatureFlags features, AuditLog audit, CancellationToken ct)
    {
        if (!features.IsOn(Feature.SnapshotRollback))
        {
            return Results.Problem(FeatureFlags.DisabledMessage(Feature.SnapshotRollback), statusCode: StatusCodes.Status403Forbidden);
        }

        var (host, provider, problem) = await ResolveAsync(id, db, providers, ct);
        if (problem is not null)
        {
            return problem;
        }

        RollbackStarted started;
        try
        {
            started = await provider!.RollbackSnapshotAsync(host!.ExternalId!, name, ct);
        }
        catch (IntegrationException ex)
        {
            return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
        }

        var now = DateTime.UtcNow;
        await EndOpenJobsAsync(db, id, name, now, ct);
        host!.ReleaseCheckRequestedAt = now;
        audit.Add("host.snapshot.rollback", $"{host.Name}: {name}{(started.Started ? "" : " (machine stays off)")}",
            siteId: host.SiteId, hostId: host.Id);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new RollbackStartedDto(name, started.Started));
    }

    /// <summary>
    /// Offene Aufträge dieses Hosts beenden, weil er zurückgerollt wird: Der zurückgerollte Host weiß nichts von dem
    /// Auftrag und würde einen wartenden gleich wieder abholen – im schlimmsten Fall genau das Upgrade, das eben
    /// schiefgegangen ist. Laufende gelten als gescheitert, wartende als abgebrochen; Ergebnis und Log bleiben.
    /// Rückgabe: Zahl der beendeten Aufträge.
    /// </summary>
    public static async Task<int> EndOpenJobsAsync(AppDbContext db, Guid hostId, string snapshot, DateTime now, CancellationToken ct)
    {
        var reason = L.T($"Der Host wurde auf den Snapshot {snapshot} zurückgerollt; der Auftrag gilt damit als beendet.",
            $"The host was rolled back to snapshot {snapshot}, so this job is over.");
        var open = await db.Jobs.Where(j => j.HostId == hostId && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ToListAsync(ct);
        foreach (var job in open)
        {
            job.Status = job.Status == JobStatus.Running ? JobStatus.Failed : JobStatus.Cancelled;
            job.FinishedAt = now;
            job.Result = reason;
            job.ProtectedSecret = null; // ein Passwort im Auftrag nie liegen lassen
        }

        return open.Count;
    }

    /// <summary>Host mit Zuordnung und passendem Anbieter; sonst steht in Problem, was fehlt.</summary>
    private static async Task<(ManagedHost? Host, IVirtualizationProvider? Provider, IResult? Problem)> ResolveAsync(
        Guid id, AppDbContext db, VirtualizationProviderFactory providers, CancellationToken ct)
    {
        var host = await db.Hosts.Include(h => h.Integration).SingleOrDefaultAsync(h => h.Id == id, ct);
        if (host is null || host.IsRevoked)
        {
            return (null, null, Results.NotFound());
        }

        if (host.Integration is not { Enabled: true } integration || string.IsNullOrEmpty(host.ExternalId))
        {
            return (null, null, Results.Problem(L.T("Keine Proxmox-/Hetzner-Zuordnung für diesen Host.", "No Proxmox/Hetzner mapping for this host."),
                statusCode: StatusCodes.Status409Conflict));
        }

        return providers.For(integration) is { } provider
            ? (host, provider, null)
            : (null, null, Results.Problem(L.T("Diese Verbindung kann keine Snapshots.", "This connection cannot do snapshots."),
                statusCode: StatusCodes.Status409Conflict));
    }
}
