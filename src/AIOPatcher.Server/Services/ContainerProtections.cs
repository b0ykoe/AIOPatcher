using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Schutz vor dem Löschen: was jemand behalten will, obwohl es meist steht (z. B. ein Rechnungsprogramm, das nur zum
/// Rechnungschreiben läuft). Geschützt wird ein ganzer Server, ein Stack oder ein einzelner Container, jeweils über den Namen;
/// so hält der Schutz auch, wenn ein Container neu angelegt wird oder der Stack gerade ganz weg ist ("compose down").
/// <list type="bullet">
/// <item>Geschütztes steht nicht unter "Aufräumen" und lässt sich von hier aus nicht löschen, auch nicht seine Volumes.</item>
/// <item>Aktualisieren, Starten und Stoppen gehen weiter, ungenutzte Images und der Build-Cache dürfen weg (neu ziehbar).</item>
/// </list>
/// Ansichten fragen über <see cref="ContainerUpdateState"/>, das Löschen fragt <see cref="Refuses"/>; beides liest dieselben Einträge.
/// </summary>
public sealed class ContainerProtections
{
    public const string Host = "host";
    public const string Stack = "stack";
    public const string Container = "container";

    /// <summary>Höchstens so viele Stacks bzw. Container je Anfrage.</summary>
    public const int MaxNames = 200;

    public static readonly ContainerProtections None = new([]);

    private readonly HashSet<(Guid HostId, string Scope, string Name)> _entries;

    private ContainerProtections(IEnumerable<(Guid, string, string)> entries) => _entries = [.. entries];

    public static async Task<ContainerProtections> LoadAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct) =>
        hostIds.Count == 0 ? None : new((await db.ContainerProtections.AsNoTracking().Where(p => hostIds.Contains(p.HostId)).ToListAsync(ct)).Select(p => (p.HostId, p.Scope, p.Name)));

    /// <summary>Wodurch der Container geschützt ist, das Umfassendste zuerst (<see cref="Host"/>, <see cref="Stack"/>, <see cref="Container"/>); null = gar nicht.</summary>
    public string? Of(Guid hostId, string name, string? project) =>
        _entries.Count == 0 ? null
        : _entries.Contains((hostId, Host, "")) ? Host
        : project is not null && _entries.Contains((hostId, Stack, project)) ? Stack
        : _entries.Contains((hostId, Container, name)) ? Container
        : null;

    public string? Of(ContainerInfo c) => Of(c.HostId, c.Name, c.ComposeProject);

    public bool HostProtected(Guid hostId) => _entries.Contains((hostId, Host, ""));

    public IReadOnlyList<string> Names(Guid hostId, string scope) => _entries.Where(e => e.HostId == hostId && e.Scope == scope).Select(e => e.Name).Order(StringComparer.Ordinal).ToList();

    /// <summary>
    /// Warum der Auftrag nichts löschen darf, mit Namen; null = nichts Geschütztes dabei. Volumes erkennt der Server am Präfix des
    /// Compose-Projekts; der Agent prüft zusätzlich ihr Label (<see cref="ContainerManageRequest.KeepProjects"/>).
    /// </summary>
    /// <param name="known">Container des Hosts mit ihrem Compose-Projekt.</param>
    public string? Refuses(Guid hostId, ContainerManageRequest request, IEnumerable<(string Name, string? Project)> known)
    {
        if (!_entries.Any(e => e.HostId == hostId))
        {
            return null;
        }

        var volumes = request.VolumeNames ?? [];
        List<string> kept = request.Op switch
        {
            ContainerOps.Remove => known.Where(k => request.Containers?.Contains(k.Name) == true && Of(hostId, k.Name, k.Project) is not null).Select(k => k.Name).ToList(),
            ContainerOps.Down => request.Project is { } project && (HostProtected(hostId) || _entries.Contains((hostId, Stack, project))) ? [project]
                : known.Where(k => k.Project == request.Project && Of(hostId, k.Name, k.Project) is not null).Select(k => k.Name).ToList(),
            // Alle ungenutzten Volumes auf einmal: Dabei lässt sich nichts ausnehmen
            ContainerOps.Prune when request.Volumes => HostProtected(hostId) ? [L.T("alle Volumes", "all volumes")] : [.. Names(hostId, Stack), .. Names(hostId, Container)],
            ContainerOps.Clean => volumes.Where(v => HostProtected(hostId) || Names(hostId, Stack).Any(s => v.StartsWith($"{s}_", StringComparison.Ordinal))).ToList(),
            _ => [],
        };
        if (kept.Count == 0)
        {
            return null;
        }

        var names = string.Join(", ", kept.Take(5)) + (kept.Count > 5 ? $" +{kept.Count - 5}" : "");
        return L.T($"Vor dem Löschen geschützt: {names}. Soll es wirklich weg, zuerst unter Inventar → Stacks den Schutz aufheben.",
            $"Protected from deletion: {names}. If it really should go, remove the protection under Inventory → Stacks first.");
    }
}
