using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Update-Stand eines Hosts, die einzige Quelle für alle Zähler: Startseite, Host-Liste, Host-Seite, Berichte, CSV und geteilte
/// Sites lesen nur noch hier. Wer selbst <c>PendingUpdates</c> zählt, zeigt früher oder später eine andere Zahl als der Rest.
/// </summary>
/// <param name="System">Systemupdates, die ein Patch-Job installiert (ohne zurückgehaltene).</param>
/// <param name="Security">Davon Sicherheitsupdates.</param>
/// <param name="Held">Zurückgehaltene Systemupdates (Regeln): Kein Job installiert sie, deshalb zählen sie nicht als offen.</param>
/// <param name="HeldSecurity">Davon Sicherheitsupdates.</param>
/// <param name="Containers">Container-Updates, siehe <see cref="ContainerRules.CountUpdatesAsync"/>.</param>
/// <param name="Programs">Programme mit Update (winget).</param>
/// <param name="KevUpdates">Systemupdates (ohne zurückgehaltene), die eine der <paramref name="KevCves"/> schließen: Patchen hilft sofort.</param>
/// <param name="KevCves">Offene, aktiv ausgenutzte Lücken, gegen die es etwas gibt (<see cref="VulnState.Fixable"/>): auch in laufenden
/// Containern und zurückgehalten, ohne akzeptierte. Nur sie sind rot. Jede Lücke steht je Host in genau einer der drei Mengen.</param>
/// <param name="KevNoFix">Offene, aktiv ausgenutzte Lücken, für die es noch keinen Fix gibt (<see cref="VulnState.NoFix"/>).</param>
/// <param name="KevNotRelevant">Aktiv ausgenutzte Lücken, die die Distribution bei sich für unwichtig hält (<see cref="VulnState.NotRelevant"/>):
/// zählen nirgends mit, werden aber genannt.</param>
/// <param name="OldestSecurity">Seit wann das älteste Sicherheitsupdate aussteht. Zurückgehaltene zählen mit: Das Risiko bleibt.</param>
public sealed record HostUpdates(int System, int Security, int Held, int HeldSecurity, int Containers, int Programs, int KevUpdates,
    IReadOnlySet<string> KevCves, IReadOnlySet<string> KevNoFix, IReadOnlySet<string> KevNotRelevant, DateTime? OldestSecurity)
{
    public static readonly HostUpdates None = new(0, 0, 0, 0, 0, 0, 0, new HashSet<string>(), new HashSet<string>(), new HashSet<string>(), null);

    /// <summary>Keine aktiv ausgenutzte Lücke mehr zu klären: Wogegen es nichts gibt, muss jemand gesehen und akzeptiert haben.</summary>
    public bool KevSettled => KevCves.Count == 0 && KevNoFix.Count == 0;

    /// <summary>Verschiedene Lücken über mehrere Hosts, jede einmal und dort, wo sie am meisten drängt: dieselben Zahlen wie auf der Sicherheitsseite.</summary>
    public static (int Fixable, int NoFix, int NotRelevant) KevTotals(IReadOnlyCollection<HostUpdates> hosts)
    {
        var fixable = hosts.SelectMany(h => h.KevCves).ToHashSet();
        var noFix = hosts.SelectMany(h => h.KevNoFix).Where(c => !fixable.Contains(c)).ToHashSet();
        var rest = hosts.SelectMany(h => h.KevNotRelevant).Where(c => !fixable.Contains(c) && !noFix.Contains(c)).ToHashSet();
        return (fixable.Count, noFix.Count, rest.Count);
    }

    /// <summary>Stand je Host; jeder angefragte Host ist enthalten.</summary>
    public static async Task<Dictionary<Guid, HostUpdates>> LoadAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, DateTime now, CancellationToken ct)
    {
        var sites = await db.Hosts.AsNoTracking().Where(h => hostIds.Contains(h.Id)).Select(h => new { h.Id, h.SiteId }).ToDictionaryAsync(h => h.Id, h => h.SiteId, ct);
        var updates = (await db.PendingUpdates.AsNoTracking().Where(u => hostIds.Contains(u.HostId))
            .Select(u => new { u.HostId, u.Name, u.IsSecurity, u.FirstSeenAt, Cves = u.IsKev ? u.Cves : null }).ToListAsync(ct)).ToLookup(u => u.HostId);
        var programs = await db.InstalledApps.AsNoTracking().Where(a => hostIds.Contains(a.HostId) && a.PackageId != null && a.AvailableVersion != null)
            .GroupBy(a => a.HostId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var containers = await ContainerRules.CountUpdatesAsync(db, hostIds, ct);
        var holds = await HoldSet.LoadAsync(db, now, ct);
        var kev = KevByHost(await VulnerabilityEndpoints.ListAsync(null, db, null, ct, onlyKev: true, hostIds));

        return sites.ToDictionary(s => s.Key, s =>
        {
            var patterns = holds.PatternsFor(s.Key, s.Value);
            var all = updates[s.Key].Select(u => (Update: u, Held: HoldSet.IsHeld(patterns, u.Name))).ToList();
            var open = all.Where(u => !u.Held).Select(u => u.Update).ToList();
            var kevs = kev.GetValueOrDefault(s.Key) ?? [];
            var cves = In(VulnState.Fixable);
            return new HostUpdates(
                open.Count,
                open.Count(u => u.IsSecurity),
                all.Count - open.Count,
                all.Count(u => u.Held && u.Update.IsSecurity),
                containers.GetValueOrDefault(s.Key),
                programs.GetValueOrDefault(s.Key),
                cves.Count == 0 ? 0 : open.Count(u => CveMapping.Split(u.Cves).Any(cves.Contains)),
                cves,
                In(VulnState.NoFix),
                In(VulnState.NotRelevant),
                all.Where(u => u.Update.IsSecurity).Min(u => (DateTime?)u.Update.FirstSeenAt));

            HashSet<string> In(VulnState state) => kevs.Where(k => k.Value == state).Select(k => k.Key).ToHashSet();
        });
    }

    /// <summary>
    /// Welche Hosts eine Lücke wirklich offen haben: nicht akzeptiert, und bei Containern nur, solange sie laufen. Steckt sie
    /// auf einem Host mehrfach, zählt der dringendste Stand.
    /// </summary>
    private static Dictionary<Guid, Dictionary<string, VulnState>> KevByHost(IEnumerable<VulnerabilityEndpoints.VulnerabilityDto> list) => list
        .SelectMany(v => v.Hosts.Where(h => !h.Acknowledged).Select(h => (h.HostId, h.State))
            .Concat(v.Containers.Where(c => c.Running && !c.Acknowledged).Select(c => (c.HostId, c.State)))
            .Select(x => (x.HostId, x.State, v.Cve)))
        .GroupBy(x => x.HostId)
        .ToDictionary(g => g.Key, g => g.GroupBy(x => x.Cve).ToDictionary(c => c.Key, c => c.Min(x => x.State)));
}

/// <summary>Regeln zum Zurückhalten, einmal geladen für viele Hosts (Host, seine Site oder global; ohne abgelaufene).</summary>
public sealed class HoldSet
{
    private readonly List<PackageHold> _holds;

    private HoldSet(List<PackageHold> holds) => _holds = holds;

    public static async Task<HoldSet> LoadAsync(AppDbContext db, DateTime now, CancellationToken ct) =>
        new(await db.PackageHolds.AsNoTracking().Where(h => h.ExpiresAt == null || h.ExpiresAt > now).ToListAsync(ct));

    public List<string> PatternsFor(Guid hostId, Guid siteId) => _holds
        .Where(h => h.HostId == hostId || (h.HostId is null && (h.SiteId is null || h.SiteId == siteId)))
        .Select(h => h.Pattern).Distinct().ToList();

    /// <summary>Trifft eine Regel auf das Update zu (Paketname, Titel oder KB-Nummer)?</summary>
    public static bool IsHeld(IReadOnlyList<string> patterns, string name) => patterns.Count > 0 && HoldPatterns.IsHeld(patterns, name, PatchRules.KbOf(name));
}
