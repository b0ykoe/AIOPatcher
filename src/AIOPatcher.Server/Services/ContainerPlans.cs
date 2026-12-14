using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Container-Auswahl für Patch-Pläne: welche Container eines Hosts ein neues Image haben, zu den Mustern der Gruppe passen
/// und sich aktualisieren lassen (<see cref="ContainerRules"/>).
/// </summary>
public static class ContainerPlans
{
    /// <summary>So viele Container nimmt der Agent je Auftrag (DockerUpdater.MaxContainers).</summary>
    public const int MaxPerJob = 100;

    private const int MaxPatterns = 30;
    private const int MaxPatternsLength = 1000;

    /// <summary>Container mit neuem Image in der Registry; Fälle zum Aufräumen sind nie dabei.</summary>
    /// <param name="Blocker">Warum er sich nicht über einen Plan aktualisieren lässt (<see cref="ContainerRules.Blocker"/>); null = geht.</param>
    public sealed record Candidate(ContainerInfo Container, string RemoteDigest, string? Blocker);

    public static async Task<ILookup<Guid, Candidate>> CandidatesAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct)
    {
        var containers = await db.Containers.AsNoTracking()
            .Where(c => hostIds.Contains(c.HostId) && c.Reference != null && c.LocalDigest != null)
            .ToListAsync(ct);
        var digests = await ContainerRules.RemoteDigestsAsync(db, containers, ct);
        return containers
            .Where(c => ContainerRules.HasNewImage(c, digests.Remote(c)) && ContainerRules.Cleanup(c) is null)
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            // Apps mit eigenem Update-Skript (z. B. mailcow) laufen für sich, siehe HostEndpoints.UpdateAllSelection und AppsAsync
            .ToLookup(c => c.HostId, c => new Candidate(c, digests[c.Reference!], ContainerRules.Blocker(c)));
    }

    /// <summary>App mit eigenem Update-Skript (Update-Rezept, z. B. mailcow): das ganze Compose-Projekt, es wird nur am Stück aktualisiert.</summary>
    /// <param name="Containers">Alle Container des Projekts, nach Namen.</param>
    public sealed record App(string Recipe, string? Project, IReadOnlyList<ContainerInfo> Containers)
    {
        /// <summary>Steht im Auftrag für das Projekt: Der Agent findet darüber Ordner und Rezept.</summary>
        public ContainerInfo Container => Containers[0];
        public string Name => UpdateRecipeCatalog.Find(Recipe)?.App ?? Recipe;
        public string? Installed => Container.UpdateRecipeVersion;
        public string? Available => Container.UpdateRecipeAvailable;

        /// <summary>Warum ein Plan das Skript jetzt nicht startet; null = es gibt eine neue Version, und er darf.</summary>
        public string? Blocker =>
            !Container.UpdateRecipeAllowed ? "notAllowed"
            : Container.UpdateRecipeCheckedAt is null ? "notChecked"
            : Container.UpdateRecipeError is not null ? "checkFailed"
            : Available is null ? "current"
            : null;

        /// <summary>"mailcow: dockerized 2026-11b (installiert: 2026-09)"</summary>
        public string NewVersion => $"{Name} {Available}" + (Installed is null ? "" : L.T($" (installiert: {Installed})", $" (installed: {Installed})"));
    }

    public static async Task<ILookup<Guid, App>> AppsAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct) =>
        (await db.Containers.AsNoTracking().Where(c => hostIds.Contains(c.HostId) && c.UpdateRecipe != null).ToListAsync(ct))
        .GroupBy(c => (c.HostId, c.UpdateRecipe, c.ComposeProject))
        .OrderBy(g => g.Key.ComposeProject, StringComparer.OrdinalIgnoreCase)
        .ToLookup(g => g.Key.HostId, g => new App(g.Key.UpdateRecipe!, g.Key.ComposeProject, g.OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase).ToList()));

    /// <summary>
    /// Gehört die App zur Auswahl der Gruppe? Muster gelten für die App als Ganzes (Name des Rezepts, Compose-Projekt), nicht für
    /// ihre einzelnen Container: Das Skript aktualisiert ohnehin alle zusammen, auch die mitgelieferte Datenbank.
    /// </summary>
    public static bool Matches(string? include, string? exclude, App app)
    {
        string?[] candidates = [app.Recipe, app.Project];
        return !HoldPatterns.IsHeld(SplitPatterns(exclude), candidates)
               && (string.IsNullOrEmpty(include) || HoldPatterns.IsHeld(SplitPatterns(include), candidates));
    }

    /// <summary>Muster aus der Eingabe säubern ("nginx, *db* " → "nginx,*db*"); null = keine.</summary>
    public static string? NormalizePatterns(string? patterns)
    {
        var result = "";
        foreach (var pattern in SplitPatterns(patterns).Where(p => p.Length <= HoldPatterns.MaxPatternLength).Distinct(StringComparer.OrdinalIgnoreCase).Take(MaxPatterns))
        {
            if (result.Length + pattern.Length + 1 > MaxPatternsLength)
            {
                break;
            }

            result += result.Length == 0 ? pattern : "," + pattern;
        }

        return result.Length == 0 ? null : result;
    }

    /// <summary>Passt die Eingabe, oder ließe <see cref="NormalizePatterns"/> etwas weg?</summary>
    public static bool ValidPatterns(string? patterns) =>
        SplitPatterns(NormalizePatterns(patterns)).Length == SplitPatterns(patterns).Distinct(StringComparer.OrdinalIgnoreCase).Count();

    public static string[] SplitPatterns(string? patterns) =>
        (patterns ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Gehört der Container zur Auswahl der Gruppe? Verglichen wird mit Name, Image (auch ohne Registry und Tag: "postgres"
    /// trifft "ghcr.io/org/postgres:16"), Compose-Projekt und "projekt/dienst". Ausnahmen gewinnen.
    /// </summary>
    public static bool Matches(string? include, string? exclude, ContainerInfo container)
    {
        var image = container.Image.Split('@')[0];
        var slash = image.LastIndexOf('/');
        var colon = image.LastIndexOf(':');
        var withoutTag = colon > slash ? image[..colon] : image;
        string?[] candidates =
        [
            container.Name, container.Image, withoutTag, withoutTag[(slash + 1)..], container.ComposeProject,
            container.ComposeProject is null ? null : $"{container.ComposeProject}/{container.ComposeService}",
        ];
        return !HoldPatterns.IsHeld(SplitPatterns(exclude), candidates)
               && (string.IsNullOrEmpty(include) || HoldPatterns.IsHeld(SplitPatterns(include), candidates));
    }

    /// <summary>So viele Namen, wie in einen Auftrag passen (Spalte fasst 4000 Zeichen); der Rest bleibt für den nächsten Durchgang.</summary>
    /// <param name="reserve">Für diesen Namen Platz lassen (Container der App, die im selben Auftrag läuft).</param>
    public static List<string> TakeForJob(IEnumerable<string> names, string? reserve = null)
    {
        var taken = new List<string>();
        var length = reserve is null ? 0 : reserve.Length + 1;
        foreach (var name in names.Take(MaxPerJob))
        {
            length += name.Length + 1;
            if (length > 4000)
            {
                break;
            }

            taken.Add(name);
        }

        return taken;
    }

    /// <summary>Warum ein Host nichts zu tun hat: Container mit neuem Image, die nicht über den Plan gehen, und der Stand der Apps mit Update-Skript.</summary>
    /// <param name="apps">Apps der Gruppe; leer, wenn sie keine Update-Skripte startet.</param>
    public static string NothingToDo(IReadOnlyList<Candidate> blocked, IReadOnlyList<App> apps)
    {
        // Container einer App: Darüber sagt der Stand der App mehr
        blocked = blocked.Where(b => !apps.Any(a => a.Recipe == b.Container.UpdateRecipe && a.Project == b.Container.ComposeProject)).ToList();
        var states = string.Concat(apps.Select(a => $" {a.Name}: {StateText(a)}."));
        if (blocked.Count == 0)
        {
            return L.T("Nichts zu tun: kein passender Container mit neuem Image.", "Nothing to do: no matching container has a new image.") + states;
        }

        var names = string.Join(", ", blocked.Take(5).Select(c => $"{c.Container.Name} ({BlockerText(c.Blocker!)})")) + (blocked.Count > 5 ? $" +{blocked.Count - 5}" : "");
        return L.T($"Nichts zu tun: Neue Images gibt es nur für Container, die sich nicht über einen Plan aktualisieren lassen: {names}.",
            $"Nothing to do: only containers that cannot be updated through a plan have new images: {names}.") + states;
    }

    private static string StateText(App app) => app.Blocker switch
    {
        "notAllowed" => L.T($"Update-Skript auf dem Host nicht freigegeben ({Endpoints.HostEndpoints.RecipePolicyKey})", $"update script not allowed on the host ({Endpoints.HostEndpoints.RecipePolicyKey})"),
        "notChecked" => L.T("der Agent hat noch nicht auf eine neue Version geprüft", "the agent has not checked for a new version yet"),
        "checkFailed" => L.T($"Prüfung auf eine neue Version gescheitert ({app.Container.UpdateRecipeError!.TrimEnd('.')})", $"check for a new version failed ({app.Container.UpdateRecipeError!.TrimEnd('.')})"),
        _ => L.T("aktuell", "up to date") + (app.Installed is null ? "" : $" ({app.Installed})"),
    };

    private static string BlockerText(string blocker) => blocker switch
    {
        "portainer" => L.T("Portainer-Stack", "Portainer stack"),
        "recipe" => L.T("eigenes Update-Skript", "own update script"),
        "agent" => L.T("Agent zu alt", "agent too old"),
        RecreateState.Self => L.T("AIOPatcher selbst", "AIOPatcher itself"),
        RecreateState.AutoRemove => L.T("mit --rm gestartet", "started with --rm"),
        RecreateState.Dependents => L.T("andere Container hängen daran", "other containers depend on it"),
        _ when blocker.StartsWith(RecreateState.ManagedPrefix, StringComparison.Ordinal) => L.T($"verwaltet von {blocker[RecreateState.ManagedPrefix.Length..]}", $"managed by {blocker[RecreateState.ManagedPrefix.Length..]}"),
        _ => L.T("nicht sicher neu anzulegen", "cannot be recreated safely"),
    };
}
