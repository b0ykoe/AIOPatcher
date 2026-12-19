using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services.Notifications;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Security;

/// <summary>
/// Merkt sich, welche Lücken noch keinen Fix haben, und meldet sich, sobald einer da ist (<see cref="NotificationEvents.FixAvailable"/>).
/// Beobachtet werden aktiv ausgenutzte (KEV) und alle, die „bis ein Update da ist“ akzeptiert sind. Was dauerhaft oder bis zu einem
/// Datum akzeptiert ist, meldet sich nicht. Der Stand kommt aus <see cref="VulnerabilityEndpoints.ListAsync"/> wie in allen Ansichten.
/// Eine neu entdeckte KEV-Lücke ohne Update meldet ebenfalls diese Klasse, einmal (<see cref="NotificationEvents.KevDetected"/>); nicht,
/// wenn die Distribution sie für unwichtig hält. Gibt es das Update von Anfang an, melden es die Bewertung bzw. der Image-Abgleich.
/// </summary>
public static class FixWatch
{
    /// <summary>
    /// So lange darf ein veröffentlichter Fix brauchen, bis der Host ihn als Update meldet. Danach stimmt meist etwas mit seinen
    /// Paketquellen nicht (Security-Repository fehlt, apt update scheitert).
    /// </summary>
    public static readonly TimeSpan PublishedGrace = TimeSpan.FromDays(2);

    /// <param name="Container">Leer = Paket des Hosts.</param>
    /// <param name="Update">Name des Updates bzw. Containers; null = noch keins.</param>
    /// <param name="Published">Veröffentlichte Version mit Fix, die der Host noch nicht als Update meldet.</param>
    private sealed record Item(VulnerabilityEndpoints.VulnerabilityDto Vulnerability, Guid HostId, string HostName, string Container, bool Running, string? Update, string? Published, VulnState State)
    {
        public string Where => Container.Length > 0 ? $"{HostName}/{Container}" : HostName;
    }

    public static async Task RunAsync(AppDbContext db, Notifier notifier, CveService? cves, DateTime now, CancellationToken ct)
    {
        var acks = (await db.VulnerabilityAcks.AsNoTracking().ToListAsync(ct)).ToLookup(a => a.CveId, StringComparer.OrdinalIgnoreCase);
        var rows = (await db.VulnerabilityWatches.ToListAsync(ct)).ToDictionary(w => (w.HostId, w.CveId, w.Container));
        var keep = new HashSet<VulnerabilityWatch>();
        var available = new List<Item>();
        var stuck = new List<Item>();
        var (found, foundPublished) = (new List<Item>(), new List<Item>());

        foreach (var item in (await VulnerabilityEndpoints.ListAsync(null, db, cves, ct)).SelectMany(ItemsOf))
        {
            var cve = item.Vulnerability.Cve;
            var mine = acks[cve].Where(a => a.Covers(item.HostId, now, fixAvailable: false)).ToList();
            if (mine.Any(a => !a.UntilFix) || (mine.Count == 0 && !item.Vulnerability.IsKev))
            {
                continue;
            }

            var row = rows.GetValueOrDefault((item.HostId, cve, item.Container));
            if (!item.Running)
            {
                // Gestoppt: gerade kein Befund, der Stand bleibt bis zum nächsten Start stehen
                if (row is not null)
                {
                    keep.Add(row);
                }

                continue;
            }

            if (item.Update is not null)
            {
                if (row is not null)
                {
                    available.Add(item);
                }

                continue; // ohne Merker gab es das Update von Anfang an: Das meldet KevDetected
            }

            if (row is null)
            {
                row = new VulnerabilityWatch { HostId = item.HostId, CveId = cve, Container = item.Container, Since = now };
                db.VulnerabilityWatches.Add(row);
            }

            keep.Add(row);
            if (item.Vulnerability.IsKev && item.State != VulnState.NotRelevant && mine.Count == 0 && !row.Reported)
            {
                row.Reported = true;
                (item.Published is null ? found : foundPublished).Add(item);
            }

            if (item.Published is null)
            {
                row.PublishedAt = null;
                row.StuckNotified = false;
            }
            else if (row.PublishedAt is null)
            {
                row.PublishedAt = now;
            }
            else if (!row.StuckNotified && now - row.PublishedAt >= PublishedGrace)
            {
                row.StuckNotified = true;
                stuck.Add(item);
            }
        }

        db.VulnerabilityWatches.RemoveRange(rows.Values.Where(w => !keep.Contains(w)));
        var hostIds = available.Concat(stuck).Concat(found).Concat(foundPublished).Select(i => i.HostId).Distinct().ToList();
        var sites = await db.Hosts.Where(h => hostIds.Contains(h.Id)).ToDictionaryAsync(h => h.Id, h => h.SiteId, ct);
        await db.SaveChangesAsync(ct);

        foreach (var site in foundPublished.GroupBy(i => sites[i.HostId]))
        {
            Publish(notifier, NotificationEvents.KevDetected, site.Key, [.. site], cve => L.T($"{cve}: aktiv ausgenutzt, Fix veröffentlicht", $"{cve}: actively exploited, fix published"),
                count => L.T($"{count} aktiv ausgenutzte Lücken, Fixes veröffentlicht", $"{count} actively exploited vulnerabilities, fixes published"),
                i => $"{i.Where} ({i.Published})",
                L.T("Der Host meldet das Update noch nicht, meist kommt es mit dem nächsten Scan.", "The host does not report the update yet, it usually shows up with the next scan."));
        }

        foreach (var site in found.GroupBy(i => sites[i.HostId]))
        {
            Publish(notifier, NotificationEvents.KevDetected, site.Key, [.. site], cve => L.T($"{cve}: aktiv ausgenutzt, noch kein Fix", $"{cve}: actively exploited, no fix yet"),
                count => L.T($"{count} aktiv ausgenutzte Lücken, noch kein Fix", $"{count} actively exploited vulnerabilities, no fix yet"),
                i => i.Where,
                L.T("Was bis dahin hilft, steht auf der Seite der Lücke. Sobald es ein Update gibt, kommt eine Nachricht.",
                    "The page of the vulnerability shows what helps until then. As soon as there is an update, you get a message."),
                NotificationSeverity.Warning);
        }

        foreach (var site in available.GroupBy(i => sites[i.HostId]))
        {
            Publish(notifier, NotificationEvents.FixAvailable, site.Key, [.. site], cve => L.T($"{cve}: Jetzt gibt es ein Update", $"{cve}: an update is available now"),
                count => L.T($"Updates für {count} Lücken, die bisher keinen Fix hatten", $"Updates for {count} vulnerabilities that had no fix until now"),
                i => i.Container.Length > 0 ? i.Where : $"{i.Where} ({i.Update})",
                site.Any(i => i.Container.Length > 0)
                    ? L.T("Ob ein neueres Image die Lücke wirklich schließt, zeigt der Abgleich nach dem Update.", "Whether a newer image really closes the vulnerability shows in the check after the update.")
                    : null);
        }

        foreach (var site in stuck.GroupBy(i => sites[i.HostId]))
        {
            Publish(notifier, NotificationEvents.FixAvailable, site.Key, [.. site], cve => L.T($"{cve}: Fix kommt auf dem Host nicht an", $"{cve}: the fix does not reach the host"),
                count => L.T($"Fixes für {count} Lücken kommen nicht an", $"Fixes for {count} vulnerabilities do not arrive"),
                i => $"{i.Where} ({i.Published})",
                L.T("Die Distribution hat den Fix veröffentlicht, der Host meldet aber kein Update. Bitte die Paketquellen prüfen (Security-Repository, „apt update“).",
                    "The distribution has published the fix, but the host reports no update. Please check its package sources (security repository, \"apt update\")."));
        }
    }

    /// <summary>Je Host und Container eine Zeile, auch wenn mehrere Pakete betroffen sind: Ein Update für eines davon zählt.</summary>
    private static IEnumerable<Item> ItemsOf(VulnerabilityEndpoints.VulnerabilityDto v) =>
        v.Hosts.GroupBy(h => (h.HostId, h.HostName))
            .Select(g => new Item(v, g.Key.HostId, g.Key.HostName, "", true, g.Select(h => h.Fix).FirstOrDefault(f => f is not null), g.Select(h => h.FixedIn).FirstOrDefault(f => f is not null), g.Min(h => h.State)))
            .Concat(v.Containers.GroupBy(c => (c.HostId, c.HostName, c.Name))
                .Select(g => new Item(v, g.Key.HostId, g.Key.HostName, g.Key.Name, g.Any(c => c.Running), g.Any(c => c.HasFix) ? g.Key.Name : null, null, g.Min(c => c.State))));

    /// <summary>Eine Nachricht je Site, nicht eine je Host und Lücke: Ein Update schließt oft mehrere, und mehrere Hosts bekommen es gleichzeitig.</summary>
    private static void Publish(Notifier notifier, NotificationEvents type, Guid siteId, List<Item> items, Func<string, string> single, Func<int, string> many,
        Func<Item, string> describe, string? hint, NotificationSeverity? severity = null)
    {
        var byCve = items.GroupBy(i => i.Vulnerability.Cve).OrderByDescending(g => g.First().Vulnerability.IsKev).ThenByDescending(g => g.First().Vulnerability.Epss ?? 0).ToList();
        var lines = byCve.Take(5).Select(g =>
        {
            var where = g.Select(describe).Distinct().ToList();
            return $"{g.Key}{(g.First().Vulnerability.KevName is { } name ? $" ({name})" : "")}: {string.Join(", ", where.Take(10))}{(where.Count > 10 ? " …" : "")}";
        }).Append(byCve.Count > 5 ? "…" : null).Append(hint).OfType<string>();
        var hosts = items.Select(i => i.HostId).Distinct().ToList();
        notifier.Publish(new Notification(type, byCve.Count == 1 ? single(byCve[0].Key) : many(byCve.Count), string.Join("\n", lines),
            severity ?? (items.Any(i => i.Vulnerability.IsKev) ? NotificationSeverity.Critical : NotificationSeverity.Warning),
            siteId, hosts.Count == 1 ? hosts[0] : null, byCve.Count == 1 ? $"/cves/{byCve[0].Key}" : "/security"));
    }
}
