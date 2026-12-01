using System.Globalization;
using System.Text;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Endpoints;

/// <summary>Patch-Bericht pro Site und Zeitraum, z. B. für Kunden oder die eigene Dokumentation.</summary>
public static class ReportEndpoints
{
    /// <summary>Security-Updates gelten als überfällig, wenn sie länger offen sind (Standard 14 Tage).</summary>
    public const int DefaultSlaDays = 14;

    public sealed record ReportRow(
        Guid HostId, string Host, string Site, string Os, string Status, string? Tags,
        int PendingUpdates, int SecurityUpdates, int KevUpdates, int? OldestSecurityDays,
        DateTime? LastPatchedAt, int JobsSucceeded, int JobsFailed, bool AutoPatch, bool RebootRequired, bool Compliant);

    public sealed record ReportSummary(int Hosts, int Compliant, double CompliancePercent, int SecurityUpdates, int KevUpdates, int JobsSucceeded, int JobsFailed);

    public sealed record PatchReport(DateTime GeneratedAt, DateTime From, DateTime To, Guid? SiteId, string? SiteName, int SlaDays, ReportSummary Summary, IReadOnlyList<ReportRow> Hosts);

    public sealed record ReleaseFindingRow(string Code, ReadinessSeverity Severity, string? Detail);

    /// <summary>Eine Zeile des Distro-Upgrade-Berichts: wo der Host steht und was dem nächsten Release im Weg ist.</summary>
    /// <param name="TargetIsPrerelease">Das nächste Release ist eine Vorabversion (nur im Kanal "prerelease").</param>
    public sealed record ReleaseRow(
        Guid HostId, string Host, string Site, string Os, string Status,
        string? Codename, string? VersionId, string? TargetName, string Method,
        bool UpgradeAvailable, int Blockers, int Warnings, DateTime? CheckedAt,
        IReadOnlyList<ReleaseFindingRow> Findings, bool TargetIsPrerelease = false);

    /// <param name="Checked">Hosts mit einem Ergebnis; davon sind <paramref name="Newest"/> schon auf dem neuesten Release.</param>
    public sealed record ReleaseSummary(int Hosts, int Checked, int Unchecked, int UpgradeAvailable, int Ready, int Blocked, int Newest);

    /// <param name="Enabled">Schalter „Upgrade-Bereitschaft“ an; sonst bleibt der Bericht leer.</param>
    /// <param name="Channel">Release-Kanal ("stable" oder "prerelease"), Einstellungen → Allgemein.</param>
    public sealed record ReleaseReport(DateTime GeneratedAt, Guid? SiteId, string? SiteName, bool Enabled, ReleaseSummary Summary, IReadOnlyList<ReleaseRow> Hosts,
        string Channel = ReleaseChannels.Stable);

    public static void MapReportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/reports").RequireAuthorization();
        group.MapGet("/patch", async (Guid? siteId, int? days, int? slaDays, AppDbContext db, AIOPatcherOptions options, CancellationToken ct) =>
            Results.Ok(await BuildAsync(db, options, siteId, days, slaDays, ct)));
        group.MapGet("/patch.csv", async (Guid? siteId, int? days, int? slaDays, AppDbContext db, AIOPatcherOptions options, CancellationToken ct) =>
        {
            var report = await BuildAsync(db, options, siteId, days, slaDays, ct);
            var name = $"aiopatcher-report-{report.SiteName ?? "all"}-{report.To:yyyy-MM-dd}.csv".Replace(' ', '-');
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ToCsv(report))).ToArray(), "text/csv; charset=utf-8", name);
        });
        group.MapGet("/release", async (Guid? siteId, AppDbContext db, AIOPatcherOptions options, FeatureFlags features, ScanSchedule schedule, CancellationToken ct) =>
            Results.Ok(await BuildReleaseAsync(db, options, features, siteId, schedule.ReleaseChannel, ct)));
        group.MapGet("/release.csv", async (Guid? siteId, AppDbContext db, AIOPatcherOptions options, FeatureFlags features, ScanSchedule schedule, CancellationToken ct) =>
        {
            var report = await BuildReleaseAsync(db, options, features, siteId, schedule.ReleaseChannel, ct);
            var name = $"aiopatcher-distro-upgrade-{report.SiteName ?? "all"}-{report.GeneratedAt:yyyy-MM-dd}.csv".Replace(' ', '-');
            return Results.File(Encoding.UTF8.GetPreamble().Concat(Encoding.UTF8.GetBytes(ToCsv(report))).ToArray(), "text/csv; charset=utf-8", name);
        });
    }

    public static async Task<PatchReport> BuildAsync(AppDbContext db, AIOPatcherOptions options, Guid? siteId, int? days, int? slaDays, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var period = Math.Clamp(days ?? 30, 1, 366);
        var sla = Math.Clamp(slaDays ?? DefaultSlaDays, 1, 365);
        var from = now.AddDays(-period);
        var onlineSince = now - options.OfflineAfter;

        var hosts = await db.Hosts
            .Where(h => !h.IsRevoked && (siteId == null || h.SiteId == siteId))
            .Select(h => new
            {
                h.Id, h.Name, Site = h.Site!.Name, h.OsName, h.OsFamily, h.OsVersion, h.LastSeenAt, h.Tags, h.RebootRequired,
                Pending = h.PendingUpdates.Count,
                Security = h.PendingUpdates.Count(u => u.IsSecurity),
                Kev = h.PendingUpdates.Count(u => u.IsKev),
                OldestSecurity = h.PendingUpdates.Where(u => u.IsSecurity).Min(u => (DateTime?)u.FirstSeenAt),
                LastPatched = h.Jobs.Where(j => j.Type == JobType.Patch && j.Status == JobStatus.Succeeded).Max(j => j.FinishedAt),
                Succeeded = h.Jobs.Count(j => j.Type == JobType.Patch && j.Status == JobStatus.Succeeded && j.FinishedAt >= from),
                Failed = h.Jobs.Count(j => j.Type == JobType.Patch && j.Status == JobStatus.Failed && j.FinishedAt >= from),
            })
            .ToListAsync(ct);
        var plans = await PatchPlans.ResolveAsync(db, ct);
        var scheduled = (await db.Runbooks.Where(r => r.ScheduleEnabled).Select(r => r.Id).ToListAsync(ct)).ToHashSet();

        var rows = hosts
            .Select(h =>
            {
                int? oldest = h.OldestSecurity is { } first ? (int)Math.Floor((now - first).TotalDays) : null;
                var compliant = h.Kev == 0 && (oldest is null || oldest < sla);
                var status = h.LastSeenAt is null ? "Pending" : h.LastSeenAt >= onlineSince ? "Online" : "Offline";
                return new ReportRow(h.Id, h.Name, h.Site, h.OsName ?? h.OsFamily.ToString(), status, h.Tags, h.Pending, h.Security, h.Kev, oldest,
                    h.LastPatched, h.Succeeded, h.Failed, plans.TryGetValue(h.Id, out var plan) && scheduled.Contains(plan.PlanId), h.RebootRequired, compliant);
            })
            .OrderBy(r => r.Compliant).ThenBy(r => r.Site).ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var compliantCount = rows.Count(r => r.Compliant);
        var summary = new ReportSummary(
            rows.Count,
            compliantCount,
            rows.Count == 0 ? 100 : Math.Round(100.0 * compliantCount / rows.Count, 1),
            rows.Sum(r => r.SecurityUpdates),
            rows.Sum(r => r.KevUpdates),
            rows.Sum(r => r.JobsSucceeded),
            rows.Sum(r => r.JobsFailed));

        var siteName = siteId is null ? null : await db.Sites.Where(s => s.Id == siteId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        return new PatchReport(now, from, now, siteId, siteName, sla, summary, rows);
    }

    /// <summary>
    /// Bereitschaft aller Linux-Hosts für das nächste Distro-Release: der jeweils letzte Stand des Agents, es wird
    /// nichts neu angefragt. Oben steht, was Arbeit macht (Blocker, dann bereit, dann neuestes Release, dann nie geprüft).
    /// </summary>
    /// <param name="channel">Release-Kanal: im Kanal "stable" zählen gespeicherte Vorabversionen nicht als nächstes Release.</param>
    public static async Task<ReleaseReport> BuildReleaseAsync(AppDbContext db, AIOPatcherOptions options, FeatureFlags features, Guid? siteId, string channel, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        channel = ReleaseChannels.Normalize(channel);
        var siteName = siteId is null ? null : await db.Sites.Where(s => s.Id == siteId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        if (!features.IsOn(Feature.ReleaseReadiness))
        {
            return new ReleaseReport(now, siteId, siteName, false, new ReleaseSummary(0, 0, 0, 0, 0, 0, 0), [], channel);
        }

        var onlineSince = now - options.OfflineAfter;
        var hosts = await db.Hosts.AsNoTracking()
            .Where(h => !h.IsRevoked && h.OsFamily == OsFamily.Linux && (siteId == null || h.SiteId == siteId))
            .Select(h => new { h.Id, h.Name, Site = h.Site!.Name, h.OsName, h.OsVersion, h.LastSeenAt })
            .ToListAsync(ct);
        var stored = await db.ReleaseReadiness.AsNoTracking().ToDictionaryAsync(r => r.HostId, ct);

        var rows = hosts
            .Select(h =>
            {
                var row = stored.GetValueOrDefault(h.Id);
                var report = ReleaseServerModule.Parse(row, channel);
                var status = h.LastSeenAt is null ? "Pending" : h.LastSeenAt >= onlineSince ? "Online" : "Offline";
                if (report is null)
                {
                    // Noch nie geprüft (oder gespeicherter Bericht nicht lesbar): nur die Spalten
                    return new ReleaseRow(h.Id, h.Name, h.Site, h.OsName ?? nameof(OsFamily.Linux), status,
                        row?.Codename, h.OsVersion, row?.TargetName, row?.Method ?? ReleaseReadinessReport.Methods.None,
                        row?.UpgradeAvailable ?? false, row?.Blockers ?? 0, row?.Warnings ?? 0, row?.CheckedAt, []);
                }

                // Aus dem Bericht selbst, nicht aus den Spalten: er ist schon auf den aktuellen Kanal zugeschnitten
                return new ReleaseRow(h.Id, h.Name, h.Site, h.OsName ?? nameof(OsFamily.Linux), status,
                    report.Codename ?? row?.Codename, report.VersionId ?? h.OsVersion, report.TargetName, report.Method,
                    report.UpgradeAvailable, report.Blockers, report.Warnings, row?.CheckedAt,
                    report.Findings.Select(x => new ReleaseFindingRow(x.Code, x.Severity, x.Detail)).ToList(), report.TargetIsPrerelease);
            })
            .OrderBy(Rank).ThenBy(r => r.Site).ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var summary = new ReleaseSummary(
            rows.Count,
            rows.Count(r => r.CheckedAt is not null),
            rows.Count(r => r.CheckedAt is null),
            rows.Count(r => r.UpgradeAvailable),
            rows.Count(r => r.UpgradeAvailable && r.Blockers == 0),
            rows.Count(r => r.UpgradeAvailable && r.Blockers > 0),
            rows.Count(r => r.CheckedAt is not null && !r.UpgradeAvailable));
        return new ReleaseReport(now, siteId, siteName, true, summary, rows, channel);

        static int Rank(ReleaseRow r) => r.CheckedAt is null ? 3 : !r.UpgradeAvailable ? 2 : r.Blockers > 0 ? 0 : 1;
    }

    public static string ToCsv(ReleaseReport report)
    {
        var sep = L.IsGerman ? ";" : ",";
        var sb = new StringBuilder();
        string[] header = L.IsGerman
            ? ["Host", "Site", "System", "Status", "Aktuelles Release", "Nächstes Release", "Weg", "Blocker", "Hinweise", "Geprüft (UTC)", "Befunde"]
            : ["Host", "Site", "System", "Status", "Current release", "Next release", "Method", "Blockers", "Notes", "Checked (UTC)", "Findings"];
        sb.AppendLine(Row(header, sep));
        foreach (var r in report.Hosts)
        {
            string[] values =
            [
                r.Host, r.Site, r.Os, r.Status, r.Codename ?? r.VersionId ?? "",
                r.TargetName is null ? "" : r.TargetIsPrerelease ? $"{r.TargetName} ({(L.IsGerman ? "Vorabversion" : "pre-release")})" : r.TargetName, r.Method,
                Num(r.Blockers), Num(r.Warnings), r.CheckedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "",
                string.Join(" | ", r.Findings.Select(x => x.Detail is null ? $"{x.Severity}: {x.Code}" : $"{x.Severity}: {x.Code} ({x.Detail})")),
            ];
            sb.AppendLine(Row(values, sep));
        }

        return sb.ToString();
    }

    public static string ToCsv(PatchReport report)
    {
        // Deutsches Excel erwartet Semikolon, englisches Komma.
        var sep = L.IsGerman ? ";" : ",";
        var sb = new StringBuilder();
        string[] header = L.IsGerman
            ? ["Host", "Site", "System", "Status", "Tags", "Offene Updates", "Security", "KEV", "Älteste Security (Tage)", "Zuletzt gepatcht (UTC)", "Patches ok", "Patches fehlgeschlagen", "Auto-Patch", "Neustart nötig", "Konform"]
            : ["Host", "Site", "System", "Status", "Tags", "Pending updates", "Security", "KEV", "Oldest security (days)", "Last patched (UTC)", "Patches ok", "Patches failed", "Auto-patch", "Reboot required", "Compliant"];
        sb.AppendLine(Row(header, sep));
        foreach (var r in report.Hosts)
        {
            string[] values =
            [
                r.Host, r.Site, r.Os, r.Status, r.Tags ?? "", Num(r.PendingUpdates), Num(r.SecurityUpdates), Num(r.KevUpdates),
                r.OldestSecurityDays?.ToString(CultureInfo.InvariantCulture) ?? "", r.LastPatchedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "",
                Num(r.JobsSucceeded), Num(r.JobsFailed), YesNo(r.AutoPatch), YesNo(r.RebootRequired), YesNo(r.Compliant),
            ];
            sb.AppendLine(Row(values, sep));
        }

        return sb.ToString();

        static string YesNo(bool b) => b ? L.T("ja", "yes") : L.T("nein", "no");
    }

    /// <summary>Eine CSV-Zeile: Trennzeichen je Sprache, Anführungszeichen verdoppelt, Formeln entschärft.</summary>
    private static string Row(IEnumerable<string> values, string sep) => string.Join(sep, values.Select(v => Escape(v, sep)));

    private static string Escape(string value, string sep) =>
        value.Contains(sep, StringComparison.Ordinal) || value.Contains('"') || value.Contains('\n') || IsFormula(value)
            ? "\"" + (IsFormula(value) ? "'" : "") + value.Replace("\"", "\"\"") + "\""
            : value;

    /// <summary>Excel wertet solche Zellen als Formel aus; ein vorangestelltes Hochkomma verhindert das.</summary>
    private static bool IsFormula(string value) =>
        value.StartsWith('=') || value.StartsWith('+') || value.StartsWith('-') || value.StartsWith('@');

    private static string Num(int n) => n.ToString(CultureInfo.InvariantCulture);
}
