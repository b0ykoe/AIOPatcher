using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AIOPatcher.Server.Services.Security;

/// <summary>Was eine Distribution in ihrem OSV-Eintrag (DEBIAN-CVE-…, UBUNTU-CVE-…) zu einer Lücke sagt.</summary>
/// <param name="Fixes">Fix-Version je Release und Quellpaket; null = dort noch offen.</param>
/// <param name="DebianVersions">Betroffene Versionen, die Debian selbst veröffentlicht hat (Quellpaket, Version).</param>
public sealed partial record DistroRecord(IReadOnlyList<CveLookupService.SystemFix> Fixes, IReadOnlySet<(string Package, string Version)> DebianVersions)
{
    /// <summary>Die Distribution führt die Lücke nicht.</summary>
    public static readonly DistroRecord Empty = new([], new HashSet<(string, string)>());

    [GeneratedRegex(@"\+b\d+$")]
    private static partial Regex BinaryRebuild();

    public static DistroRecord Parse(JsonNode root) => new(CveLookupService.ParseOsv(root).Fixes,
        (root["affected"] as JsonArray ?? []).OfType<JsonObject>()
            .Where(a => ((string?)a["package"]?["ecosystem"])?.StartsWith("Debian:", StringComparison.Ordinal) == true)
            .SelectMany(a => (a["versions"] as JsonArray ?? []).Select(v => ((string?)a["package"]?["name"] ?? "", (string?)v ?? "")))
            .ToHashSet());

    /// <summary>Version, in der die Distribution die Lücke behoben hat und die hier noch fehlt; null = kein Fix oder schon installiert.</summary>
    public string? MissingFix(string ecosystem, string package, string? installed)
    {
        var fixedIn = DebianVersion.Max(Fixes.Where(f => f.Package == package && string.Equals(f.System, ecosystem, StringComparison.OrdinalIgnoreCase)).Select(f => f.FixedIn));
        return fixedIn is not null && installed is not null && DebianVersion.Compare(installed, fixedIn) < 0 ? fixedIn : null;
    }

    /// <summary>Stammt diese Version von Debian? Fremde Quellen (NodeSource, Proxmox) bauen unter demselben Namen, ihre Versionen stehen nicht in der Liste.</summary>
    public bool IsDebianBuild(string package, string? version) => version is not null && DebianVersions.Contains((package, BinaryRebuild().Replace(version, "")));
}

/// <summary>Holt die OSV-Einträge der Distributionen, jeden höchstens einmal je Durchlauf. Nach mehreren Fehlern wird nicht weiter gefragt.</summary>
public sealed class DistroRecords(HttpClient http, ILogger logger)
{
    /// <summary>Obergrenze je Durchlauf. Gefragt wird nur nach Lücken, die in der Liste stehen; üblich sind einige Dutzend.</summary>
    public const int MaxRequests = 500;

    private const int MaxFailures = 3;

    private readonly Dictionary<string, DistroRecord?> _seen = new(StringComparer.OrdinalIgnoreCase);
    private int _failures;

    /// <summary>null = gerade nicht zu bekommen (der letzte Stand gilt weiter).</summary>
    public async Task<DistroRecord?> GetAsync(string ecosystem, string cve, CancellationToken ct)
    {
        var prefix = ecosystem.StartsWith("Debian:", StringComparison.Ordinal) ? "DEBIAN" : ecosystem.StartsWith("Ubuntu:", StringComparison.Ordinal) ? "UBUNTU" : null;
        if (prefix is null)
        {
            return DistroRecord.Empty;
        }

        var id = $"{prefix}-{cve}";
        if (_seen.TryGetValue(id, out var known))
        {
            return known;
        }

        if (_failures >= MaxFailures || _seen.Count >= MaxRequests)
        {
            return null;
        }

        try
        {
            using var response = await http.GetAsync($"https://api.osv.dev/v1/vulns/{Uri.EscapeDataString(id)}", ct);
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return _seen[id] = DistroRecord.Empty;
            }

            response.EnsureSuccessStatusCode();
            return _seen[id] = await response.Content.ReadFromJsonAsync<JsonNode>(ct) is { } node ? DistroRecord.Parse(node) : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
        {
            _failures++;
            logger.LogWarning("OSV record {Id} not available: {Message}", id, ex.Message);
            return _seen[id] = null;
        }
    }
}
