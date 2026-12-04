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
/// einer Site, dazu die Schnellaktionen Snapshot (Proxmox VE / Hetzner) und Backup prüfen. Die Liste ist rein lesend;
/// AIOPatcher upgradet keine Releases.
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
    }

    /// <param name="Reason">Warum es nicht geht (<see cref="QuickActionReasons"/>); null = die Aktion geht.</param>
    /// <param name="Integration">Name der Verbindung, für den Tooltip ("pve · VM 131").</param>
    public sealed record QuickActionDto(bool Available, string? Reason, string? Integration, string? Machine);

    /// <param name="Kernel">Laufender Kernel, wie der Agent ihn gemeldet hat.</param>
    /// <param name="CanCheck">Agent kann release.check (Linux, Modul gemeldet und nicht abgeschaltet).</param>
    public sealed record OsInventoryRow(
        Guid HostId, string Host, string Site, OsFamily OsFamily, string Os, string? OsVersion, string? Kernel, string Status,
        string? Codename, string? VersionId, string? TargetName, string Method, bool UpgradeAvailable, int Blockers, int Warnings,
        DateTime? CheckedAt, bool TargetIsPrerelease, bool CanCheck,
        IReadOnlyList<ReportEndpoints.ReleaseFindingRow> Findings,
        QuickActionDto Snapshot, QuickActionDto Backup);

    /// <param name="Linux">Hosts, für die es überhaupt eine Release-Prüfung gibt.</param>
    public sealed record OsInventorySummary(int Hosts, int Linux, int Checked, int Unchecked, int UpgradeAvailable, int Ready, int Blocked);

    /// <param name="ReleaseChecks">Schalter „Upgrade-Bereitschaft“ an; sonst bleiben die Release-Spalten leer.</param>
    public sealed record OsInventoryDto(DateTime GeneratedAt, Guid? SiteId, string? SiteName, bool ReleaseChecks, string Channel,
        OsInventorySummary Summary, IReadOnlyList<OsInventoryRow> Hosts);

    /// <param name="Name">Name des Snapshots beim Hypervisor (aiop_JJJJMMTT_hhmmss).</param>
    public sealed record SnapshotStartedDto(string Name, string Host);

    public static void MapOsInventoryEndpoints(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();
        api.MapGet("/os-inventory", async (Guid? siteId, AppDbContext db, AIOPatcherOptions options, FeatureFlags features, ScanSchedule schedule, CancellationToken ct) =>
            Results.Ok(await BuildAsync(db, options, features, siteId, schedule.ReleaseChannel, ct)));
        api.MapPost("/hosts/{id:guid}/snapshot", Snapshot).RequireAuthorization(UserAccounts.OperatorPolicy);
    }

    /// <summary>
    /// Ein Eintrag je Host (jedes Betriebssystem), mit dem letzten gespeicherten Ergebnis der Release-Prüfung. Oben
    /// steht, was Arbeit macht: Blocker, dann bereit, dann neuestes Release, dann nie geprüft, dann ohne Prüfung.
    /// </summary>
    public static async Task<OsInventoryDto> BuildAsync(AppDbContext db, AIOPatcherOptions options, FeatureFlags features, Guid? siteId, string channel, CancellationToken ct)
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

        var rows = hosts
            .Select(h =>
            {
                var canCheck = releaseChecks && ReleaseServerModule.CanCheck(h);
                var row = stored.GetValueOrDefault(h.Id);
                var report = ReleaseServerModule.Parse(row, channel);
                var status = h.LastSeenAt is null ? "Pending" : h.LastSeenAt >= onlineSince ? "Online" : "Offline";
                var snapshot = QuickAction(h, snapshots);
                var backup = QuickAction(h, feature: true);
                return new OsInventoryRow(h.Id, h.Name, h.Site!.Name, h.OsFamily, h.OsName ?? h.OsFamily.ToString(), h.OsVersion, h.KernelVersion, status,
                    report?.Codename ?? row?.Codename, report?.VersionId ?? h.OsVersion, report?.TargetName ?? row?.TargetName,
                    report?.Method ?? row?.Method ?? ReleaseReadinessReport.Methods.None,
                    report?.UpgradeAvailable ?? row?.UpgradeAvailable ?? false, report?.Blockers ?? row?.Blockers ?? 0,
                    report?.Warnings ?? row?.Warnings ?? 0, row?.CheckedAt, report?.TargetIsPrerelease ?? false, canCheck,
                    report?.Findings.Select(x => new ReportEndpoints.ReleaseFindingRow(x.Code, x.Severity, x.Detail)).ToList() ?? [],
                    snapshot, backup);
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
            linux.Count(r => r.UpgradeAvailable && r.Blockers > 0));
        return new OsInventoryDto(now, siteId, siteName, releaseChecks, channel, summary, rows);

        static int Rank(OsInventoryRow r) => r.OsFamily != OsFamily.Linux ? 4
            : r.CheckedAt is null ? 3
            : !r.UpgradeAvailable ? 2
            : r.Blockers > 0 ? 0
            : 1;
    }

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
}
