using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>
/// Container-Auswahl für Patch-Pläne: welche Container eines Hosts ein neues Image haben, zu den Mustern der Gruppe passen
/// und sich per Compose aktualisieren lassen.
/// </summary>
public static class ContainerPlans
{
    /// <summary>So viele Container nimmt der Agent je Auftrag (DockerUpdater.MaxContainers).</summary>
    public const int MaxPerJob = 100;

    private const int MaxPatterns = 30;
    private const int MaxPatternsLength = 1000;

    /// <summary>Container mit neuem Image in der Registry.</summary>
    /// <param name="Blocker">Warum er sich nicht über einen Plan aktualisieren lässt ("portainer", "noFile", "noService", "notCompose", "recipe"); null = geht.</param>
    public sealed record Candidate(ContainerInfo Container, string RemoteDigest, string? Blocker);

    public static async Task<ILookup<Guid, Candidate>> CandidatesAsync(AppDbContext db, IReadOnlyCollection<Guid> hostIds, CancellationToken ct)
    {
        var containers = await db.Containers.AsNoTracking()
            .Where(c => hostIds.Contains(c.HostId) && c.Reference != null && c.LocalDigest != null)
            .ToListAsync(ct);
        var references = containers.Select(c => c.Reference!).Distinct().ToList();
        var digests = await db.ImageChecks.AsNoTracking()
            .Where(i => references.Contains(i.Reference) && i.RemoteDigest != null)
            .ToDictionaryAsync(i => i.Reference, i => i.RemoteDigest!, ct);
        return containers
            .Where(c => digests.TryGetValue(c.Reference!, out var remote) && !c.HasDigest(remote))
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            // Apps mit eigenem Update-Skript (z. B. mailcow) laufen für sich, siehe HostEndpoints.UpdateAllSelection
            .ToLookup(c => c.HostId, c => new Candidate(c, digests[c.Reference!], c.UpdateBlocker ?? (c.UpdateRecipe is null ? null : "recipe")));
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
    public static List<string> TakeForJob(IEnumerable<string> names)
    {
        var taken = new List<string>();
        var length = 0;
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

    /// <summary>Warum ein Host nichts zu tun hat, mit den Containern, die ein neues Image haben, aber nicht über den Plan gehen.</summary>
    public static string NothingToDo(IReadOnlyList<Candidate> blocked)
    {
        if (blocked.Count == 0)
        {
            return L.T("Nichts zu tun: kein passender Container mit neuem Image.", "Nothing to do: no matching container has a new image.");
        }

        var names = string.Join(", ", blocked.Take(5).Select(c => $"{c.Container.Name} ({BlockerText(c.Blocker!)})")) + (blocked.Count > 5 ? $" +{blocked.Count - 5}" : "");
        return L.T($"Nichts zu tun: Neue Images gibt es nur für Container, die sich nicht über einen Plan aktualisieren lassen: {names}.",
            $"Nothing to do: only containers that cannot be updated through a plan have new images: {names}.");
    }

    private static string BlockerText(string blocker) => blocker switch
    {
        "portainer" => L.T("Portainer-Stack", "Portainer stack"),
        "noFile" => L.T("Compose-Datei fehlt", "compose file missing"),
        "noService" => L.T("steht nicht mehr in der Compose-Datei", "no longer in the compose file"),
        "recipe" => L.T("eigenes Update-Skript", "own update script"),
        _ => L.T("ohne Compose gestartet", "started without Compose"),
    };
}
