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
        DateTime? LastPatchedAt, int JobsSucceeded, int JobsFailed, bool AutoPatch, bool RebootRequired, bool Compliant,
        int HeldUpdates = 0, int HeldSecurityUpdates = 0, int ContainerUpdates = 0, int ProgramUpdates = 0, int KevCves = 0,
        int KevNoFix = 0, int KevNotRelevant = 0);

    /// <param name="KevCves">Verschiedene offene KEV-Lücken über alle Hosts, gegen die es etwas gibt, wie auf Startseite und Sicherheitsseite.</param>
    /// <param name="KevNoFix">Davon getrennt: noch ohne Fix.</param>
    /// <param name="KevNotRelevant">Davon getrennt: laut Distribution nicht relevant.</param>
    public sealed record ReportSummary(int Hosts, int Compliant, double CompliancePercent, int SecurityUpdates, int KevUpdates, int JobsSucceeded, int JobsFailed,
        int KevCves = 0, int KevNoFix = 0, int KevNotRelevant = 0);

    public sealed record PatchReport(DateTime GeneratedAt, DateTime From, DateTime To, Guid? SiteId, string? SiteName, int SlaDays, ReportSummary Summary, IReadOnlyList<ReportRow> Hosts);

    public sealed record ReleaseFindingRow(string Code, ReadinessSeverity Severity, string? Detail);

    /// <summary>Eine Zeile des Distro-Upgrade-Berichts: wo der Host steht und was dem nächsten Release im Weg ist.</summary>
    /// <param name="TargetIsPrerelease">Das nächste Release ist eine Vorabversion (nur im Kanal "prerelease").</param>
    /// <param name="Support">Sicherheitsunterstützung des laufenden Releases; null = kein Datum bekannt.</param>
    public sealed record ReleaseRow(
        Guid HostId, string Host, string Site, string Os, string Status,
        string? Codename, string? VersionId, string? TargetName, string Method,
        bool UpgradeAvailable, int Blockers, int Warnings, DateTime? CheckedAt,
        IReadOnlyList<ReleaseFindingRow> Findings, bool TargetIsPrerelease = false, SupportStatus? Support = null);

    /// <param name="Checked">Hosts mit einem Ergebnis; davon sind <paramref name="Newest"/> schon auf dem neuesten Release.</param>
    /// <param name="Unsupported">Hosts auf einem Release, für das es keine Sicherheitsupdates mehr gibt.</param>
    /// <param name="SupportEnding">Hosts, deren Unterstützung in weniger als einem halben Jahr endet.</param>
    public sealed record ReleaseSummary(int Hosts, int Checked, int Unchecked, int UpgradeAvailable, int Ready, int Blocked, int Newest,
        int Unsupported = 0, int SupportEnding = 0);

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
            return Csv.File(ToCsv(report), name);
        });
        group.MapGet("/release", async (Guid? siteId, AppDbContext db, AIOPatcherOptions options, FeatureFlags features, ScanSchedule schedule, CancellationToken ct) =>
            Results.Ok(await BuildReleaseAsync(db, options, features, siteId, schedule.ReleaseChannel, ct)));
        group.MapGet("/release.csv", async (Guid? siteId, AppDbContext db, AIOPatcherOptions options, FeatureFlags features, ScanSchedule schedule, CancellationToken ct) =>
        {
            var report = await BuildReleaseAsync(db, options, features, siteId, schedule.ReleaseChannel, ct);
            var name = $"aiopatcher-distro-upgrade-{report.SiteName ?? "all"}-{report.GeneratedAt:yyyy-MM-dd}.csv".Replace(' ', '-');
            return Csv.File(ToCsv(report), name);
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
                // „Mit Fehlern erledigt" zählt als gepatcht: der Host hat die Updates bekommen, die gingen.
                LastPatched = h.Jobs.Where(j => j.Type == JobType.Patch && (j.Status == JobStatus.Succeeded || j.Status == JobStatus.SucceededWithErrors)).Max(j => j.FinishedAt),
                Succeeded = h.Jobs.Count(j => j.Type == JobType.Patch && (j.Status == JobStatus.Succeeded || j.Status == JobStatus.SucceededWithErrors) && j.FinishedAt >= from),
                Failed = h.Jobs.Count(j => j.Type == JobType.Patch && j.Status == JobStatus.Failed && j.FinishedAt >= from),
            })
            .ToListAsync(ct);
        var updates = await HostUpdates.LoadAsync(db, hosts.Select(h => h.Id).ToList(), now, ct);
        var plans = await PatchPlans.ResolveAsync(db, ct);
        var scheduled = (await db.Runbooks.Where(r => r.ScheduleEnabled).Select(r => r.Id).ToListAsync(ct)).ToHashSet();

        var rows = hosts
            .Select(h =>
            {
                var open = updates[h.Id];
                int? oldest = open.OldestSecurity is { } first ? (int)Math.Floor((now - first).TotalDays) : null;
                var compliant = open.KevSettled && (oldest is null || oldest < sla);
                var status = h.LastSeenAt is null ? "Pending" : h.LastSeenAt >= onlineSince ? "Online" : "Offline";
                return new ReportRow(h.Id, h.Name, h.Site, h.OsName ?? h.OsFamily.ToString(), status, h.Tags, open.System, open.Security, open.KevUpdates, oldest,
                    h.LastPatched, h.Succeeded, h.Failed, plans.TryGetValue(h.Id, out var plan) && scheduled.Contains(plan.PlanId), h.RebootRequired, compliant,
                    open.Held, open.HeldSecurity, open.Containers, open.Programs, open.KevCves.Count, open.KevNoFix.Count, open.KevNotRelevant.Count);
            })
            .OrderBy(r => r.Compliant).ThenBy(r => r.Site).ThenBy(r => r.Host, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var compliantCount = rows.Count(r => r.Compliant);
        var kev = HostUpdates.KevTotals(updates.Values);
        var summary = new ReportSummary(
            rows.Count,
            compliantCount,
            rows.Count == 0 ? 100 : Math.Round(100.0 * compliantCount / rows.Count, 1),
            rows.Sum(r => r.SecurityUpdates),
            rows.Sum(r => r.KevUpdates),
            rows.Sum(r => r.JobsSucceeded),
            rows.Sum(r => r.JobsFailed),
            kev.Fixable, kev.NoFix, kev.NotRelevant);

        var siteName = siteId is null ? null : await db.Sites.Where(s => s.Id == siteId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        return new PatchReport(now, from, now, siteId, siteName, sla, summary, rows);
    }

    /// <summary>
    /// Bereitschaft aller Linux-Hosts für das nächste Distro-Release: der jeweils letzte Stand des Agents, es wird
    /// nichts neu angefragt. Oben steht, was Arbeit macht (ohne Sicherheitsunterstützung, dann Blocker, dann bereit, dann
    /// neuestes Release, dann nie geprüft).
    /// </summary>
    /// <param name="channel">Release-Kanal: im Kanal "stable" zählen gespeicherte Vorabversionen nicht als nächstes Release.</param>
    /// <param name="today">Stichtag für das Support-Ende; null = heute (setzen nur Tests, damit sie nicht mit der Zeit kippen).</param>
    public static async Task<ReleaseReport> BuildReleaseAsync(AppDbContext db, AIOPatcherOptions options, FeatureFlags features, Guid? siteId, string channel, CancellationToken ct,
        DateOnly? today = null)
    {
        var now = DateTime.UtcNow;
        channel = ReleaseChannels.Normalize(channel);
        var siteName = siteId is null ? null : await db.Sites.Where(s => s.Id == siteId).Select(s => s.Name).FirstOrDefaultAsync(ct);
        if (!features.IsOn(Feature.ReleaseReadiness))
        {
            return new ReleaseReport(now, siteId, siteName, false, new ReleaseSummary(0, 0, 0, 0, 0, 0, 0), [], channel);
        }

        var onlineSince = now - options.OfflineAfter;
        var stored = await db.ReleaseReadiness.AsNoTracking().ToDictionaryAsync(r => r.HostId, ct);

        // Jeder Host mit einem Release-Pfad: Linux immer, Windows, sobald sein Agent die Prüfung meldet (oder sie
        // schon einmal gelaufen ist). Windows-Hosts mit altem Agent bleiben draußen, statt leere Zeilen zu füllen.
        var hosts = (await db.Hosts.AsNoTracking().Include(h => h.Site)
                .Where(h => !h.IsRevoked && (siteId == null || h.SiteId == siteId))
                .ToListAsync(ct))
            .Where(h => h.OsFamily == OsFamily.Linux || ReleaseServerModule.CanCheck(h) || stored.ContainsKey(h.Id))
            .Select(h => new { h.Id, h.Name, Site = h.Site!.Name, h.OsName, h.OsVersion, h.LastSeenAt, h.OsFamily })
            .ToList();

        var day = today ?? DateOnly.FromDateTime(now);
        var rows = hosts
            .Select(h =>
            {
                var row = stored.GetValueOrDefault(h.Id);
                var report = ReleaseServerModule.Parse(row, channel);
                var status = h.LastSeenAt is null ? "Pending" : h.LastSeenAt >= onlineSince ? "Online" : "Offline";
                var support = DistroSupport.Status(h.OsName, report?.VersionId ?? h.OsVersion, report?.Codename ?? row?.Codename, day);
                if (report is null)
                {
                    // Noch nie geprüft (oder gespeicherter Bericht nicht lesbar): nur die Spalten
                    return new ReleaseRow(h.Id, h.Name, h.Site, h.OsName ?? h.OsFamily.ToString(), status,
                        row?.Codename, h.OsVersion, row?.TargetName, row?.Method ?? ReleaseReadinessReport.Methods.None,
                        row?.UpgradeAvailable ?? false, row?.Blockers ?? 0, row?.Warnings ?? 0, row?.CheckedAt, [], Support: support);
                }

                // Aus dem Bericht selbst, nicht aus den Spalten: er ist schon auf den aktuellen Kanal zugeschnitten
                return new ReleaseRow(h.Id, h.Name, h.Site, h.OsName ?? h.OsFamily.ToString(), status,
                    report.Codename ?? row?.Codename, report.VersionId ?? h.OsVersion, report.TargetName, report.Method,
                    report.UpgradeAvailable, report.Blockers, report.Warnings, row?.CheckedAt,
                    report.Findings.Select(x => new ReleaseFindingRow(x.Code, x.Severity, x.Detail)).ToList(), report.TargetIsPrerelease, support);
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
            rows.Count(r => r.CheckedAt is not null && !r.UpgradeAvailable),
            rows.Count(r => r.Support?.State == SupportState.Ended),
            rows.Count(r => r.Support?.State == SupportState.EndingSoon));
        return new ReleaseReport(now, siteId, siteName, true, summary, rows, channel);

        // Ohne Sicherheitsupdates ganz nach oben: das drängt mehr als ein Blocker auf dem Weg zum nächsten Release.
        static int Rank(ReleaseRow r) => r.Support?.State == SupportState.Ended ? -1
            : r.CheckedAt is null ? 3 : !r.UpgradeAvailable ? 2 : r.Blockers > 0 ? 0 : 1;
    }

    /// <summary>Ein Wort für die CSV-Spalte: In welcher Phase steht die Sicherheitsunterstützung des Releases?</summary>
    private static string SupportText(SupportStatus? support) => support?.State switch
    {
        SupportState.Supported => L.T("unterstützt", "supported"),
        SupportState.EndingSoon => L.T("endet bald", "ends soon"),
        SupportState.Extended => support?.Extension ?? L.T("verlängert", "extended"),
        SupportState.Ended => L.T("keine Updates mehr", "no more updates"),
        _ => "",
    };

    public static string ToCsv(ReleaseReport report)
    {
        var sep = Csv.Separator;
        var sb = new StringBuilder();
        string[] header = L.IsGerman
            ? ["Host", "Site", "System", "Status", "Aktuelles Release", "Unterstützung", "Unterstützt bis", "Nächstes Release", "Weg", "Blocker", "Hinweise", "Geprüft (UTC)", "Befunde"]
            : ["Host", "Site", "System", "Status", "Current release", "Support", "Supported until", "Next release", "Method", "Blockers", "Notes", "Checked (UTC)", "Findings"];
        sb.AppendLine(Csv.Row(header, sep));
        foreach (var r in report.Hosts)
        {
            string[] values =
            [
                r.Host, r.Site, r.Os, r.Status, r.Codename ?? r.VersionId ?? "",
                SupportText(r.Support), r.Support?.End.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
                r.TargetName is null ? "" : r.TargetIsPrerelease ? $"{r.TargetName} ({(L.IsGerman ? "Vorabversion" : "pre-release")})" : r.TargetName, r.Method,
                Csv.Num(r.Blockers), Csv.Num(r.Warnings), r.CheckedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "",
                string.Join(" | ", r.Findings.Select(x => x.Detail is null ? $"{x.Severity}: {x.Code}" : $"{x.Severity}: {x.Code} ({x.Detail})")),
            ];
            sb.AppendLine(Csv.Row(values, sep));
        }

        return sb.ToString();
    }

    public static string ToCsv(PatchReport report)
    {
        var sep = Csv.Separator;
        var sb = new StringBuilder();
        string[] header = L.IsGerman
            ? ["Host", "Site", "System", "Status", "Tags", "Offene Updates", "Security", "KEV", "Älteste Security (Tage)", "Zuletzt gepatcht (UTC)", "Patches ok", "Patches fehlgeschlagen", "Auto-Patch", "Neustart nötig", "Konform", "Container-Updates", "Programm-Updates", "Zurückgehalten", "KEV ohne Fix", "KEV nicht relevant"]
            : ["Host", "Site", "System", "Status", "Tags", "Pending updates", "Security", "KEV", "Oldest security (days)", "Last patched (UTC)", "Patches ok", "Patches failed", "Auto-patch", "Reboot required", "Compliant", "Container updates", "Program updates", "Held", "KEV without fix", "KEV not relevant"];
        sb.AppendLine(Csv.Row(header, sep));
        foreach (var r in report.Hosts)
        {
            string[] values =
            [
                r.Host, r.Site, r.Os, r.Status, r.Tags ?? "", Csv.Num(r.PendingUpdates), Csv.Num(r.SecurityUpdates), Csv.Num(r.KevCves),
                r.OldestSecurityDays?.ToString(CultureInfo.InvariantCulture) ?? "", r.LastPatchedAt?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "",
                Csv.Num(r.JobsSucceeded), Csv.Num(r.JobsFailed), Csv.YesNo(r.AutoPatch), Csv.YesNo(r.RebootRequired), Csv.YesNo(r.Compliant),
                Csv.Num(r.ContainerUpdates), Csv.Num(r.ProgramUpdates), Csv.Num(r.HeldUpdates), Csv.Num(r.KevNoFix), Csv.Num(r.KevNotRelevant),
            ];
            sb.AppendLine(Csv.Row(values, sep));
        }

        return sb.ToString();
    }
}
