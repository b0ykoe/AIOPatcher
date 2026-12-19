using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Security;

/// <summary>
/// Lücken in den Images von Containern, für den Containers-Reiter und Inventar → Stacks. Eingeteilt (<see cref="VulnStates"/>) und
/// akzeptiert wird genau wie auf der Sicherheitsseite (<see cref="VulnerabilityEndpoints.ListAsync"/>), sonst wäre dieselbe Lücke
/// hier rot und dort nicht.
/// </summary>
public sealed class ContainerVulns
{
    private readonly ILookup<string, (ImageVulnerability Row, CveInfo? Info)> _rows;
    private readonly HashSet<(string Source, string Cve)> _unimportant;
    private readonly ILookup<string, VulnerabilityAck> _acks;
    private readonly ContainerUpdateState _state;
    private readonly DateTime _now;

    private ContainerVulns(ILookup<string, (ImageVulnerability Row, CveInfo? Info)> rows, HashSet<(string Source, string Cve)> unimportant,
        ILookup<string, VulnerabilityAck> acks, ContainerUpdateState state, DateTime now)
    {
        (_rows, _unimportant, _acks, _state, _now) = (rows, unimportant, acks, state, now);
    }

    /// <summary>Eine Lücke in einem Paket des Images.</summary>
    public sealed record Hit(ImageVulnerability Row, CveInfo? Info, VulnState State, bool Acknowledged);

    /// <summary>Verschiedene Lücken eines Containers; jede steckt in genau einer der Zahlen <paramref name="Open"/>, <paramref name="NotRelevant"/>, <paramref name="Accepted"/>.</summary>
    /// <param name="Open">Offen: mit oder ohne Fix, weder akzeptiert noch unwichtig.</param>
    /// <param name="Kev">Davon aktiv ausgenutzt, und ein neueres Image liegt bereit. Nur das ist rot.</param>
    /// <param name="KevNoFix">Davon aktiv ausgenutzt, noch ohne neueres Image.</param>
    /// <param name="NotRelevant">Laut Distribution unwichtig.</param>
    /// <param name="KevNotRelevant">Von den unwichtigen: aktiv ausgenutzt.</param>
    public sealed record Counts(int Open, int Kev, int KevNoFix, int NotRelevant, int KevNotRelevant, int Accepted, double? MaxEpss);

    public static async Task<ContainerVulns> LoadAsync(AppDbContext db, IReadOnlyCollection<ContainerInfo> containers, ContainerUpdateState state, DateTime now, CancellationToken ct)
    {
        var imageIds = containers.Select(c => c.ImageId).OfType<string>().Distinct().ToList();
        var rows = await db.ImageVulnerabilities.AsNoTracking().Where(v => imageIds.Contains(v.ImageId)).ToListAsync(ct);
        var ids = rows.Select(r => r.CveId).Distinct().ToList();
        var infos = await db.CveInfos.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, ct);
        return new ContainerVulns(
            rows.ToLookup(r => r.ImageId, r => (r, infos.GetValueOrDefault(r.CveId))),
            await DebianTracker.UnimportantAsync(db, ids, ct),
            (await db.VulnerabilityAcks.AsNoTracking().ToListAsync(ct)).ToLookup(a => a.CveId, StringComparer.OrdinalIgnoreCase),
            state, now);
    }

    public List<Hit> Of(ContainerInfo c)
    {
        if (c.ImageId is null)
        {
            return [];
        }

        // Was hilft, hängt nur am Container und daran, ob die Distribution die Lücke für unwichtig hält
        var (open, rated) = (Stand(false), Stand(true));
        return _rows[c.ImageId].Select(r =>
        {
            var stand = VulnStates.IsRated(r.Row, _unimportant) ? rated : open;
            return new Hit(r.Row, r.Info, stand.State, _acks[r.Row.CveId].Any(a => a.Covers(c.HostId, _now, stand.HasFix)));
        }).ToList();

        CveLookupService.AffectedContainer Stand(bool isRated) => CveLookupService.AffectedContainer.Of(c, "", null, _state, isRated);
    }

    public Counts CountsOf(ContainerInfo c)
    {
        var hits = Of(c);
        // Steckt eine Lücke in mehreren Paketen, zählt der dringendste Stand
        var open = hits.Where(h => !h.Acknowledged).GroupBy(h => h.Row.CveId).Select(g => (State: g.Min(h => h.State), IsKev: g.First().Info?.IsKev == true)).ToList();
        return new Counts(
            open.Count(v => v.State != VulnState.NotRelevant),
            open.Count(v => v is { IsKev: true, State: VulnState.Fixable }),
            open.Count(v => v is { IsKev: true, State: VulnState.NoFix }),
            open.Count(v => v.State == VulnState.NotRelevant),
            open.Count(v => v is { IsKev: true, State: VulnState.NotRelevant }),
            hits.Select(h => h.Row.CveId).Distinct().Count() - open.Count,
            hits.Max(h => h.Info?.Epss));
    }
}
