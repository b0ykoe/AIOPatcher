using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Update-Stand einer Menge Container, einmal geladen: Was die Registry anbietet, ob der Agent des Hosts aktualisieren kann und
/// zu welchem Portainer-Stack ein Container gehört. Alle Ansichten fragen hier und wenden <see cref="ContainerRules"/> nicht selbst
/// an; so kann keine ein Update zeigen, von dem eine andere nichts weiß.
/// </summary>
public sealed class ContainerUpdateState
{
    private readonly Dictionary<string, ImageCheck> _checks;
    private readonly HashSet<Guid> _able;
    private readonly PortainerHostStacks _stacks;

    private ContainerUpdateState(Dictionary<string, ImageCheck> checks, HashSet<Guid> able, PortainerHostStacks stacks, ContainerProtections protections) =>
        (_checks, _able, _stacks, Protections) = (checks, able, stacks, protections);

    /// <summary>Was auf diesen Hosts vor dem Löschen geschützt ist.</summary>
    public ContainerProtections Protections { get; }

    public static async Task<ContainerUpdateState> LoadAsync(AppDbContext db, IReadOnlyCollection<ContainerInfo> containers, CancellationToken ct)
    {
        var references = containers.Select(c => c.Reference).OfType<string>().Distinct().ToList();
        var checks = references.Count == 0 ? [] : await db.ImageChecks.AsNoTracking().Where(i => references.Contains(i.Reference)).ToDictionaryAsync(i => i.Reference, ct);
        var hostIds = containers.Select(c => c.HostId).Distinct().ToList();
        var modules = await db.Hosts.AsNoTracking().Where(h => hostIds.Contains(h.Id)).Select(h => new { h.Id, h.ReportedModules }).ToListAsync(ct);
        var able = modules.Where(h => ModuleJson.Supports(h.ReportedModules, AgentModules.Docker, ModuleActions.AppUpdate)).Select(h => h.Id).ToHashSet();
        return new ContainerUpdateState(checks, able, await PortainerHostStacks.LoadAsync(db, containers, ct),
            await ContainerProtections.LoadAsync(db, hostIds, ct));
    }

    /// <summary>Letzte Abfrage der Registry zu seinem Image; null = keine.</summary>
    public ImageCheck? Check(ContainerInfo c) => c.Reference is null ? null : _checks.GetValueOrDefault(c.Reference);

    /// <summary>Digest, den die Registry zu seinem Tag zuletzt gemeldet hat.</summary>
    public string? Remote(ContainerInfo c) => Check(c)?.RemoteDigest;

    /// <summary>Sein Stack in einer verbundenen Portainer-Instanz; null = keiner.</summary>
    public HostStack? Stack(ContainerInfo c) => _stacks.Of(c);

    /// <summary>Ältere Agents melden Container, können sie aber nicht aktualisieren.</summary>
    public bool AgentCan(Guid hostId) => _able.Contains(hostId);

    /// <summary>In der Registry liegt ein neues Image, auch wenn es sich hier nicht einspielen lässt.</summary>
    public bool HasNewImage(ContainerInfo c) => ContainerRules.HasNewImage(c, Remote(c));

    /// <summary>Update, das der Agent einspielt.</summary>
    public bool IsAgentUpdate(ContainerInfo c) => AgentCan(c.HostId) && ContainerRules.IsUpdate(c, Remote(c));

    /// <summary>Update, das über Portainer kommt, immer mit dem ganzen Stack.</summary>
    public bool IsStackUpdate(ContainerInfo c) => HasNewImage(c) && Stack(c) is { Blocker: null };

    /// <summary>Zählt als Update: neues Image, und es lässt sich von hier aus einspielen.</summary>
    public bool IsUpdate(ContainerInfo c) => IsAgentUpdate(c) || IsStackUpdate(c);

    /// <summary>Übrig geblieben und deshalb unter "Aufräumen" (<see cref="ContainerRules.Cleanup"/>); Geschütztes will jemand behalten und steht nie dort.</summary>
    public string? Cleanup(ContainerInfo c) => Protections.Of(c) is null ? ContainerRules.Cleanup(c) : null;

    /// <summary>Warum sich ein neues Image hier nicht einspielen lässt; null = es geht.</summary>
    public string? Blocker(ContainerInfo c) => Stack(c) is { } stack ? stack.Blocker : AgentCan(c.HostId) ? ContainerRules.Blocker(c) : "agent";
}
