using System.Net;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AIOPatcher.Contracts;

namespace AIOPatcher.Server.Services.Security;

/// <summary>Einstufung eines Pakets in einem Release, z. B. trixie, axis, "ignored", "Minor issue".</summary>
public sealed record DistroNoteEntry(string Release, string Package, string State, string? Reason);

/// <summary>Begründung der Distribution zu einer Lücke: warum es (noch) keinen Fix gibt oder warum sie dort nicht zählt.</summary>
/// <param name="Source">"Debian" oder "Ubuntu".</param>
/// <param name="Text">Anmerkung des Sicherheitsteams im Wortlaut (englisch), ohne Links auf Commits.</param>
/// <param name="Mitigation">Empfohlene Gegenmaßnahme, falls die Distribution eine nennt.</param>
public sealed partial record DistroNote(string Source, string Url, string? Text, string? Mitigation, IReadOnlyList<DistroNoteEntry> Entries)
{
    /// <summary>Anmerkungen können seitenlang sein; den Rest zeigt der Link.</summary>
    private const int MaxText = 700;

    [GeneratedRegex(@"<h2>Notes</h2>\s*<pre>(.*?)</pre>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex NotesBlock();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex LineBreak();

    [GeneratedRegex("<[^>]+>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"^\[(?<release>[a-z]+)\] - (?<package>\S+) <(?<state>[a-z-]+)>(?: \((?<reason>.*)\))?$")]
    private static partial Regex ReleaseEntry();

    public bool IsEmpty => Text is null && Mitigation is null && Entries.Count == 0;

    public static string DebianUrl(string cve) => $"https://security-tracker.debian.org/tracker/{Uri.EscapeDataString(cve)}";

    public static string UbuntuUrl(string cve) => $"https://ubuntu.com/security/{Uri.EscapeDataString(cve)}";

    public static string UbuntuApi(string cve) => $"https://ubuntu.com/security/cves/{Uri.EscapeDataString(cve)}.json";

    /// <summary>
    /// Abschnitt „Notes“ der Tracker-Seite. Das Daten-JSON des Trackers enthält ihn nicht. Ändert Debian den Aufbau der Seite,
    /// fehlt die Begründung, und es bleibt beim Link.
    /// </summary>
    public static DistroNote? ParseDebian(string cve, string html)
    {
        if (NotesBlock().Match(html) is not { Success: true } block)
        {
            return null;
        }

        var entries = new List<DistroNoteEntry>();
        var paragraphs = new List<string>();
        var open = false; // Debian bricht Sätze nach rund 80 Zeichen um: aufeinanderfolgende Zeilen gehören zusammen
        foreach (var line in LineBreak().Split(block.Groups[1].Value).Select(l => WebUtility.HtmlDecode(Tag().Replace(l, "")).Trim()))
        {
            if (ReleaseEntry().Match(line) is { Success: true } m)
            {
                entries.Add(new DistroNoteEntry(m.Groups["release"].Value, m.Groups["package"].Value, m.Groups["state"].Value, NullIfEmpty(m.Groups["reason"].Value)));
                open = false;
            }
            else if (line.Length == 0 || line.Contains("://", StringComparison.Ordinal) || line.StartsWith('['))
            {
                open = false; // Verweise auf Commits und Meldungen
            }
            else if (open)
            {
                paragraphs[^1] += " " + line;
            }
            else
            {
                paragraphs.Add(line);
                open = true;
            }
        }

        var note = new DistroNote("Debian", DebianUrl(cve), Cut(string.Join("\n", paragraphs)), null, entries);
        return note.IsEmpty ? null : note;
    }

    /// <summary>Ubuntu-Sicherheitsseite als JSON: Anmerkungen, Gegenmaßnahme und Stand je Paket und Release.</summary>
    public static DistroNote? ParseUbuntu(string cve, JsonNode root)
    {
        var texts = (root["notes"] as JsonArray ?? []).Select(n => ((string?)n?["note"])?.Trim())
            .Where(n => !string.IsNullOrEmpty(n) && !n.StartsWith("Priority reason:", StringComparison.OrdinalIgnoreCase))
            .Select(n => Unwrap(n!));
        var entries = (root["packages"] as JsonArray ?? []).OfType<JsonObject>()
            .SelectMany(p => (p["statuses"] as JsonArray ?? []).OfType<JsonObject>().Select(s =>
                new DistroNoteEntry((string?)s["release_codename"] ?? "", (string?)p["name"] ?? "", (string?)s["status"] ?? "", NullIfEmpty((string?)s["description"]))))
            .Where(e => e is { Release.Length: > 0, Package.Length: > 0, State.Length: > 0 } && e.State != "DNE")
            .ToList();
        var note = new DistroNote("Ubuntu", UbuntuUrl(cve), Cut(string.Join("\n", texts)), Cut(Unwrap((string?)root["mitigation"] ?? "")), entries);
        return note.IsEmpty ? null : note;
    }

    /// <summary>Nur, was die eigenen Systeme betrifft: Eine CVE wie „HTTP/2 Rapid Reset“ führt Dutzende Pakete in allen Releases.</summary>
    /// <param name="affected">Betroffene Quellpakete je OSV-Ökosystem ("Debian:13", "openssh").</param>
    public DistroNote For(IEnumerable<(string? Ecosystem, string Package)> affected)
    {
        var wanted = affected.Where(a => a.Ecosystem?.StartsWith(Source + ":", StringComparison.Ordinal) == true)
            .Select(a => (DistroSupport.Find(Source, a.Ecosystem!.Split(':')[1])?.Codename, a.Package)).ToHashSet();
        return this with { Entries = Entries.Where(e => wanted.Contains((e.Release, e.Package))).ToList() };
    }

    /// <summary>Harte Umbrüche im Satz entfernen, Absätze behalten.</summary>
    private static string Unwrap(string text) => string.Join("\n", text.Replace("\r", "").Split("\n\n").Select(p => p.Replace('\n', ' ').Trim()).Where(p => p.Length > 0));

    private static string? Cut(string text) => text.Length == 0 ? null : text.Length <= MaxText ? text : text[..MaxText].TrimEnd() + " …";

    private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
