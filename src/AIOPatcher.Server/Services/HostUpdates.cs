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
/// <param name="KevCves">Offene, aktiv ausgenutzte Lücken wie auf der Sicherheitsseite: auch in laufenden Containern und ohne
/// Update, ohne akzeptierte.</param>
/// <param name="OldestSecurity">Seit wann das älteste Sicherheitsupdate aussteht. Zurückgehaltene zählen mit: Das Risiko bleibt.</param>
public sealed record HostUpdates(int System, int Security, int Held, int HeldSecurity, int Containers, int Programs, int KevUpdates,
    IReadOnlySet<string> KevCves, DateTime? OldestSecurity)
{
    public static readonly HostUpdates None = new(0, 0, 0, 0, 0, 0, 0, new HashSet<string>(), null);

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
            var cves = kev.GetValueOrDefault(s.Key) ?? None.KevCves;
            return new HostUpdates(
                open.Count,
                open.Count(u => u.IsSecurity),
                all.Count - open.Count,
                all.Count(u => u.Held && u.Update.IsSecurity),
                containers.GetValueOrDefault(s.Key),
                programs.GetValueOrDefault(s.Key),
                cves.Count == 0 ? 0 : open.Count(u => CveMapping.Split(u.Cves).Any(cves.Contains)),
                cves,
                all.Where(u => u.Update.IsSecurity).Min(u => (DateTime?)u.Update.FirstSeenAt));
        });
    }

    /// <summary>Welche Hosts eine Lücke wirklich offen haben: nicht akzeptiert, und bei Containern nur, solange sie laufen.</summary>
    private static Dictionary<Guid, HashSet<string>> KevByHost(IEnumerable<VulnerabilityEndpoints.VulnerabilityDto> list) => list
        .SelectMany(v => v.Hosts.Where(h => !h.Acknowledged).Select(h => h.HostId)
            .Concat(v.Containers.Where(c => c.Running && !c.Acknowledged).Select(c => c.HostId))
            .Select(id => (Host: id, v.Cve)))
        .GroupBy(x => x.Host)
        .ToDictionary(g => g.Key, g => g.Select(x => x.Cve).ToHashSet());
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
