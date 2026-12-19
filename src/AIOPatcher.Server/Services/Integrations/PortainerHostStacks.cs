using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services.Integrations;

/// <summary>Portainer-Stack, dessen Container auf einem Host mit Agent laufen.</summary>
/// <param name="Containers">Alle Container des Stacks, wie Portainer sie zuletzt gemeldet hat.</param>
/// <param name="Blocker">Warum AIOPatcher ihn nicht von sich aus ausrollt (siehe <see cref="PortainerHostStacks"/>); null = geht.</param>
public sealed record HostStack(Guid IntegrationId, string Portainer, PortainerStack Stack, IReadOnlyList<HostStackContainer> Containers, string? Blocker)
{
    public string Name => Stack.Name;
    public (Guid, int) Key => (IntegrationId, Stack.Id);
}

/// <param name="Outdated">true = neues Image in der Registry, false = aktuell, null = unbekannt (siehe <see cref="PortainerClient.IsOutdated"/>).</param>
/// <param name="Since">Seit wann die Registry dieses Image anbietet.</param>
public sealed record HostStackContainer(PortainerContainer Container, bool? Outdated, DateTime? Since);

/// <summary>
/// Ordnet Containern, die ein Agent meldet, ihren Portainer-Stack zu. Beide Seiten nennen dieselbe Container-ID; nur die zählt,
/// nicht der Name: So passt der Stack sicher zum Host, auch wenn zwei Umgebungen gleichnamige Stacks haben. Hat eine Seite nach
/// einem Update noch den alten Stand, gibt es keine Zuordnung, und es startet auch nichts doppelt.
/// </summary>
public sealed class PortainerHostStacks
{
    /// <summary>Integration abgeschaltet.</summary>
    public const string Off = "portainerOff";

    /// <summary>Umgebung für Portainer nicht erreichbar.</summary>
    public const string Offline = "portainerOffline";

    /// <summary>In Portainer angehalten: Ein Update würde ihn wieder starten.</summary>
    public const string Stopped = "stackStopped";

    /// <summary>Enthält AIOPatcher oder Portainer: Das Update risse genau den ab, der es ausführt.</summary>
    public const string Self = "stackSelf";

    /// <summary>Kubernetes-Stacks rollt AIOPatcher nicht aus.</summary>
    public const string Kubernetes = "kubernetes";

    public static readonly PortainerHostStacks None = new([]);

    private readonly Dictionary<string, HostStack> _byContainer;

    private PortainerHostStacks(Dictionary<string, HostStack> byContainer) => _byContainer = byContainer;

    public HostStack? Of(ContainerInfo container) =>
        container.UpdateBlocker == "portainer" && container.ContainerId is { } id ? _byContainer.GetValueOrDefault(id) : null;

    /// <summary>
    /// Warum ein Stack nicht als Update zählt; null = er lässt sich ausrollen. Die eine Regel für alle: Host-Liste, Startseite,
    /// Pläne, Stacks-Seite, Integrationen und Benachrichtigung.
    /// </summary>
    public static string? BlockerOf(bool enabled, PortainerStack stack, PortainerEnvironment? environment) =>
        stack.Type == PortainerClient.KubernetesStack ? Kubernetes
        : !enabled ? Off
        : IsSelf(stack) ? Self
        : environment is { Status: 2 } ? Offline
        : stack.Status == PortainerClient.StatusInactive ? Stopped
        : null;

    /// <summary>Stacks mit neuem Image, die sich ausrollen lassen: Das sind die Updates einer Portainer-Instanz.</summary>
    public static List<PortainerStack> Updates(bool enabled, PortainerStatus status, IReadOnlyDictionary<string, ImageCheck> checks) =>
        status.Stacks.Where(s => s.Containers.Any(c => PortainerClient.IsOutdated(c, checks) == true)
                                 && BlockerOf(enabled, s, status.Environments.FirstOrDefault(e => e.Id == s.EnvironmentId)) is null).ToList();

    /// <summary>Läuft in dem Stack AIOPatcher oder Portainer selbst? Dann nie von hier ausrollen, auch nicht von Hand.</summary>
    public static bool IsSelf(PortainerStack stack) => stack.Containers.Any(IsSelf);

    /// <summary>Stacks der Container, die laut Agent zu Portainer gehören. Fragt die Integrationen nur ab, wenn es welche gibt.</summary>
    public static async Task<PortainerHostStacks> LoadAsync(AppDbContext db, IEnumerable<ContainerInfo> containers, CancellationToken ct)
    {
        var wanted = containers.Where(c => c.UpdateBlocker == "portainer").Select(c => c.ContainerId).OfType<string>().ToHashSet(StringComparer.Ordinal);
        if (wanted.Count == 0)
        {
            return None;
        }

        var integrations = await db.Integrations.AsNoTracking().Where(i => i.Type == IntegrationType.Portainer && i.StatusJson != null)
            .Select(i => new { i.Id, i.Name, i.Enabled, i.StatusJson }).ToListAsync(ct);
        var found = integrations
            .Select(i => (Integration: i, Status: PortainerMonitor.Parse(i.StatusJson)))
            .Where(x => x.Status is not null)
            .SelectMany(x => x.Status!.Stacks
                .Where(s => s.Type != PortainerClient.KubernetesStack && s.Containers.Any(c => c.Id is not null && wanted.Contains(c.Id)))
                .Select(s => (x.Integration, Stack: s, Environment: x.Status.Environments.FirstOrDefault(e => e.Id == s.EnvironmentId))))
            .ToList();
        var checks = await PortainerMonitor.ChecksAsync(db, found.SelectMany(f => f.Stack.Containers).Select(c => c.Reference).OfType<string>().Distinct().ToList(), ct);

        var byContainer = new Dictionary<string, HostStack>(StringComparer.Ordinal);
        foreach (var (integration, stack, environment) in found.OrderByDescending(f => f.Integration.Enabled)) // zweimal angebunden: die aktive zählt
        {
            var blocker = BlockerOf(integration.Enabled, stack, environment);
            var hostStack = new HostStack(integration.Id, integration.Name, stack,
                stack.Containers.Select(c => new HostStackContainer(c, PortainerClient.IsOutdated(c, checks),
                    c.Reference is null ? null : checks.GetValueOrDefault(c.Reference)?.RemoteDigestSince)).ToList(), blocker);
            foreach (var id in stack.Containers.Select(c => c.Id).OfType<string>())
            {
                byContainer.TryAdd(id, hostStack);
            }
        }

        return new PortainerHostStacks(byContainer);
    }

    /// <summary>AIOPatcher-Server oder Portainer selbst, am Image erkannt.</summary>
    private static bool IsSelf(PortainerContainer container)
    {
        var name = container.Image.Split('@')[0];
        name = name[(name.LastIndexOf('/') + 1)..].Split(':')[0];
        return name is "aiopatcher-server" or "portainer" or "portainer-ce" or "portainer-ee" || container.Image.Contains("portainer/agent", StringComparison.Ordinal);
    }
}
