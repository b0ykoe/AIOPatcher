using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Die eine Regel dafür, was bei Containern als Update zählt. Alle Zähler, Listen, Meldungen, "Alle aktualisieren", Pläne und
/// die CVE-Ansichten fragen hier, damit überall dieselbe Zahl steht:
/// <list type="bullet">
/// <item>Update: neues Image in der Registry, und der Agent kann es hier einspielen (Compose-Dienst mit vorhandener Datei oder
/// einzelner Container). Ob er läuft, ist egal; gestoppte bleiben danach gestoppt.</item>
/// <item>Container eines Portainer-Stacks zählen, wenn AIOPatcher mit Portainer verbunden ist und den Stack dort ausrollen kann.
/// Das geht nur für den ganzen Stack, siehe <see cref="PortainerHostStacks"/>; <see cref="IsUpdate"/> meint allein den Agent.</item>
/// <item>Apps mit eigenem Update-Skript (mailcow) zählen einmal je App und nur, wenn es eine neue Version gibt.</item>
/// <item>Aufräumen: Dienst steht nicht mehr in der Compose-Datei, die Datei fehlt, oder der Container ist der alte Stand eines
/// abgebrochenen Updates. Zählt nie als Update.</item>
/// </list>
/// </summary>
public static class ContainerRules
{
    /// <summary>Warum der Container ein Fall zum Aufräumen ist ("noFile", "noService", "backup"); null = keiner.</summary>
    public static string? Cleanup(ContainerInfo c) => c.UpdateBlocker is "noFile" or "noService" or RecreateState.Backup ? c.UpdateBlocker : null;

    /// <summary>Läuft er gerade? Unbekannt zählt als laufend, damit nichts Riskantes unter den Tisch fällt.</summary>
    public static bool IsRunning(ContainerInfo c) => c.State is null or "running" or "restarting" or "paused";

    /// <summary>In der Registry liegt ein anderes Image als das, auf dem der Container läuft (egal, ob es sich einspielen lässt).</summary>
    public static bool HasNewImage(ContainerInfo c, string? remoteDigest) => remoteDigest is not null && c.LocalDigest is not null && !c.HasDigest(remoteDigest);

    /// <summary>Warum ein neues Image hier nicht per "Aktualisieren" ankommt: <see cref="ContainerInfo.UpdateBlocker"/> oder "recipe" (eigenes Update-Skript).</summary>
    public static string? Blocker(ContainerInfo c) => c.UpdateBlocker ?? (c.UpdateRecipe is null ? null : "recipe");

    /// <summary>Update, das der Agent einspielen kann.</summary>
    public static bool IsUpdate(ContainerInfo c, string? remoteDigest) => HasNewImage(c, remoteDigest) && Blocker(c) is null;

    /// <summary>Digest je Referenz, wie ihn die Registry zuletzt gemeldet hat.</summary>
    public static async Task<Dictionary<string, string>> RemoteDigestsAsync(AppDbContext db, IEnumerable<ContainerInfo> containers, CancellationToken ct)
    {
        var references = containers.Select(c => c.Reference).OfType<string>().Distinct().ToList();
        return references.Count == 0 ? [] : await db.ImageChecks.AsNoTracking()
            .Where(i => references.Contains(i.Reference) && i.RemoteDigest != null)
            .ToDictionaryAsync(i => i.Reference, i => i.RemoteDigest!, ct);
    }

    public static string? Remote(this IReadOnlyDictionary<string, string> digests, ContainerInfo c) => c.Reference is null ? null : digests.GetValueOrDefault(c.Reference);

    /// <summary>Container-Updates je Host: Container mit einspielbarem neuem Image (Agent oder Portainer) plus Apps mit neuer Version. Hosts ohne Updates fehlen.</summary>
    public static async Task<Dictionary<Guid, int>> CountUpdatesAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct)
    {
        var containers = await db.Containers.AsNoTracking()
            .Where(c => hostIds.Contains(c.HostId) && (c.UpdateRecipeAvailable != null || c.Reference != null && c.LocalDigest != null))
            .ToListAsync(ct);
        var digests = await RemoteDigestsAsync(db, containers, ct);
        var withContainers = containers.Select(c => c.HostId).Distinct().ToList();
        var modules = await db.Hosts.AsNoTracking().Where(h => withContainers.Contains(h.Id)).Select(h => new { h.Id, h.ReportedModules }).ToListAsync(ct);
        var able = modules.Where(h => ModuleJson.Supports(h.ReportedModules, AgentModules.Docker, ModuleActions.AppUpdate)).Select(h => h.Id).ToHashSet();
        var stacks = await PortainerHostStacks.LoadAsync(db, containers, ct);
        return containers.Where(c => able.Contains(c.HostId) || stacks.Of(c) is not null).GroupBy(c => c.HostId)
            .Select(g => (Host: g.Key, Count: g.Count(c => IsUpdate(c, digests.Remote(c)) || (HasNewImage(c, digests.Remote(c)) && stacks.Of(c) is { Blocker: null }))
                                              + g.Where(c => c.UpdateRecipe is not null && c.UpdateRecipeAvailable is not null).DistinctBy(c => (c.UpdateRecipe, c.ComposeProject)).Count()))
            .Where(x => x.Count > 0)
            .ToDictionary(x => x.Host, x => x.Count);
    }

    /// <summary>Klare Absage auf "Aktualisieren", mit dem Weg, der stattdessen hilft.</summary>
    public static string Explain(ContainerInfo c, string blocker) => blocker switch
    {
        "portainer" => L.T("Der Container gehört zu einem Portainer-Stack. Er wird nur mit dem ganzen Stack aktualisiert: „Stack aktualisieren“ unter Inventar → Stacks oder „Pull and redeploy“ in Portainer.",
            "The container belongs to a Portainer stack. It is only updated with the whole stack: \"Update stack\" under Inventory → Stacks or \"Pull and redeploy\" in Portainer."),
        "noFile" => L.T("Die Compose-Datei des Containers liegt nicht (mehr) auf dem Host.", "The container's compose file is no longer on the host."),
        "noService" => L.T($"Der Dienst {c.ComposeService} steht nicht mehr in der Compose-Datei ({c.ComposeFiles}). Der Container ist übrig geblieben; wird er nicht mehr gebraucht, kann er gelöscht werden.",
            $"The service {c.ComposeService} is no longer in the compose file ({c.ComposeFiles}). The container is a leftover; remove it if it is no longer needed."),
        "agent" => L.T("Der Agent auf diesem Host ist zu alt, um Container ohne Compose zu aktualisieren; er aktualisiert sich gleich selbst.",
            "The agent on this host is too old to update containers without Compose; it will update itself shortly."),
        RecreateState.Backup => L.T("Das ist der alte Stand eines Containers, der nach einem unterbrochenen Update stehen geblieben ist. Läuft der aktuelle, kann er gelöscht werden.",
            "This is the previous version of a container, left over from an interrupted update. If the current one works, it can be deleted."),
        RecreateState.Self => L.T("Das ist AIOPatcher selbst. Bitte „Jetzt aktualisieren“ an der Versionsanzeige oder aiopatcher-update auf dem Host verwenden.",
            "This is AIOPatcher itself. Please use \"Update now\" at the version display or aiopatcher-update on the host."),
        RecreateState.AutoRemove => L.T("Der Container wurde mit --rm gestartet: Docker löscht ihn beim Stoppen, es gäbe keinen Weg zurück. Bitte von Hand neu starten.",
            "The container was started with --rm: Docker deletes it when it stops, so there would be no way back. Please start it again by hand."),
        RecreateState.Pinned => L.T("Das Image ist auf einen festen Stand gesetzt (Digest oder Image-ID statt Tag).", "The image is pinned to a fixed version (digest or image ID instead of a tag)."),
        RecreateState.Dependents => L.T("Andere Container nutzen das Netzwerk dieses Containers oder sind mit ihm verlinkt und verlören die Verbindung. Bitte zusammen mit ihnen neu anlegen.",
            "Other containers use this container's network or link to it and would lose their connection. Please recreate them together."),
        RecreateState.PartnerGone => L.T("Der Container nutzt das Netzwerk eines Containers, den es nicht mehr gibt.", "The container uses the network of a container that no longer exists."),
        RecreateState.NoEngine => L.T("Der Agent erreicht die Docker-Schnittstelle (Socket) auf diesem Host nicht.", "The agent cannot reach the Docker API (socket) on this host."),
        _ when blocker.StartsWith(RecreateState.ManagedPrefix, StringComparison.Ordinal) => L.T($"Der Container wird von {blocker[RecreateState.ManagedPrefix.Length..]} verwaltet. Bitte dort aktualisieren.",
            $"The container is managed by {blocker[RecreateState.ManagedPrefix.Length..]}. Please update it there."),
        _ => L.T("Der Container lässt sich von hier aus nicht sicher neu anlegen.", "The container cannot be recreated safely from here."),
    };
}
