using System.Text.RegularExpressions;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Ordnet kaputte Paketquellen ihrer Datei unter /etc/apt zu und deaktiviert sie auf Wunsch. Deaktiviert wird nur,
/// was sicher ist: dauerhaft kaputt (404 / kein Release mehr) und keine Quelle der Distribution (Debian, Ubuntu,
/// Proxmox). Ist in einer eigenen Datei unter sources.list.d jeder Eintrag kaputt, wandert die ganze Datei nach
/// /etc/apt/aiopatcher-disabled (zurück per mv). Sonst werden nur die betroffenen Zeilen auskommentiert – so geht
/// auch die typische Installations-DVD (file:/cdrom) in /etc/apt/sources.list weg, ohne die übrigen Zeilen
/// anzufassen; eine Kopie der Originaldatei liegt vorher im selben Sicherungsordner.
/// </summary>
public static partial class AptSources
{
    public const string SourcesDirectory = "/etc/apt/sources.list.d";
    public const string MainList = "/etc/apt/sources.list";
    public const string BackupDirectory = "/etc/apt/aiopatcher-disabled";

    // Quellen der Distribution fasst AIOPatcher nie an, auch wenn sie kaputt sind (z. B. Proxmox-Enterprise ohne Abo)
    private static readonly string[] ProtectedHosts = ["debian.org", "ubuntu.com", "canonical.com", "proxmox.com"];

    // Lokale Installationsmedien: apt meldet sie je nach Eintrag als "cdrom:[Ubuntu …]" oder als "file:/cdrom"
    private static readonly string[] MediaPrefixes = ["cdrom:", "file:/cdrom", "file:/media/cdrom"];

    public sealed record Entry(string Uri, string Suite)
    {
        public string Source => $"{Uri} {Suite}";
    }

    /// <summary>Was an einer Datei geändert wurde: entweder verschoben (MovedTo) oder Zeilen auskommentiert (Backup).</summary>
    public sealed record Change(string File, string? MovedTo, string? Backup, IReadOnlyList<string> Sources);

    // eigenständige Klammer zwischen Leerzeichen: Optionen ("deb [arch=amd64] https://…")
    [GeneratedRegex(@"\s\[[^\]]*\]\s")]
    private static partial Regex OptionGroup();

    // Klammer an der Adresse: Beschriftung eines Mediums ("cdrom:[Ubuntu-Server 22.04 …]/"), sie fällt weg
    [GeneratedRegex(@"\[[^\]]*\]")]
    private static partial Regex Label();

    /// <summary>Eine Zeile einer .list-Datei ("deb [opts] URI suite comp…"); null = keine Quelle.</summary>
    public static Entry? ParseEntry(string line)
    {
        line = line.Trim();
        if (!line.StartsWith("deb ", StringComparison.Ordinal) && !line.StartsWith("deb-src ", StringComparison.Ordinal))
        {
            return null;
        }

        var parts = Label().Replace(OptionGroup().Replace(line, " "), "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 3 ? new Entry(Normalize(parts[1]), parts[2]) : null;
    }

    /// <summary>Einträge einer .list-Datei.</summary>
    public static List<Entry> ParseList(string text) =>
        text.Split('\n').Select(ParseEntry).OfType<Entry>().Distinct().ToList();

    /// <summary>Einträge einer .sources-Datei (deb822: Absätze mit URIs/Suites, "Enabled: no" zählt nicht).</summary>
    public static List<Entry> ParseSources(string text)
    {
        var entries = new List<Entry>();
        foreach (var stanza in text.Replace("\r", "").Split("\n\n"))
        {
            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in stanza.Split('\n'))
            {
                if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line.StartsWith('#'))
                {
                    continue; // Fortsetzungszeilen (z. B. eingebetteter Signed-By-Schlüssel) und Kommentare
                }

                var colon = line.IndexOf(':');
                if (colon > 0)
                {
                    fields[line[..colon].Trim()] = line[(colon + 1)..].Trim();
                }
            }

            if (fields.GetValueOrDefault("Enabled")?.Equals("no", StringComparison.OrdinalIgnoreCase) == true)
            {
                continue;
            }

            var uris = fields.GetValueOrDefault("URIs")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            var suites = fields.GetValueOrDefault("Suites")?.Split(' ', StringSplitOptions.RemoveEmptyEntries) ?? [];
            entries.AddRange(uris.SelectMany(u => suites.Select(s => new Entry(Normalize(u), s))));
        }

        return entries.Distinct().ToList();
    }

    private static string Normalize(string uri) => uri.TrimEnd('/');

    private static string NormalizeSource(string source)
    {
        var parts = source.Split(' ', 2);
        return parts.Length == 2 ? $"{Normalize(parts[0])} {parts[1]}" : source;
    }

    public static bool IsProtected(string uri) =>
        System.Uri.TryCreate(uri, UriKind.Absolute, out var u)
        && ProtectedHosts.Any(h => u.Host.Equals(h, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase));

    private static bool IsMedia(string uri) => MediaPrefixes.Any(p => uri.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Zeile und Meldung von apt zusammenbringen. Normalerweise Zeichen für Zeichen; bei einem Installationsmedium
    /// meldet apt eine andere Schreibweise als in der Datei steht ("cdrom:[Ubuntu 22.04 …]" wird zu "file:/cdrom").
    /// </summary>
    private static bool Matches(Entry entry, string source)
    {
        if (entry.Source.Equals(source, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var parts = source.Split(' ', 2);
        return parts.Length == 2
            && IsMedia(entry.Uri)
            && IsMedia(parts[0])
            && entry.Suite.Equals(parts[1], StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Datei je Quelle suchen und festlegen, ob sie automatisch deaktiviert werden darf.</summary>
    public static IReadOnlyList<BrokenAptSource> Classify(IReadOnlyList<BrokenAptSource> broken, string directory = SourcesDirectory, string mainList = MainList)
    {
        if (broken.Count == 0)
        {
            return broken;
        }

        var files = ReadAll(directory, mainList);
        if (files.Count == 0)
        {
            return broken;
        }

        var permanent = broken.Where(b => b.Permanent).Select(b => NormalizeSource(b.Source)).ToList();

        return broken.Select(b =>
        {
            var source = NormalizeSource(b.Source);
            var file = files.FirstOrDefault(f => f.Entries.Any(e => Matches(e, source)));
            if (file.Path is null)
            {
                return b;
            }

            // Einzelne Zeilen auskommentieren geht nur in .list-Dateien; deb822 (.sources) nur als ganze Datei, dort
            // hat jeder Absatz sein eigenes "Enabled: no", das AIOPatcher nicht umschreibt.
            var fixable = b.Permanent
                && file.Entries.Where(e => Matches(e, source)).All(e => !IsProtected(e.Uri))
                && (IsList(file.Path) || CanMove(file.Path, file.Entries, permanent, directory));
            return b with { File = file.Path, Fixable = fixable };
        }).ToList();
    }

    /// <summary>
    /// Die als Fixable erkannten Quellen abschalten: ganze Datei verschieben, wenn darin jeder Eintrag kaputt ist,
    /// sonst nur die betroffenen Zeilen auskommentieren. Rückgabe: was je Datei passiert ist.
    /// </summary>
    public static IReadOnlyList<Change> DisableBroken(
        IReadOnlyList<BrokenAptSource> broken,
        string directory = SourcesDirectory,
        string backupDirectory = BackupDirectory,
        string mainList = MainList)
    {
        var changes = new List<Change>();
        foreach (var group in broken.Where(b => b is { Fixable: true, File: not null }).GroupBy(b => b.File!, StringComparer.Ordinal))
        {
            var sources = group.Select(b => NormalizeSource(b.Source)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            try
            {
                if (CanMove(group.Key, Read(group.Key), sources, directory) && Disable(group.Key, directory, backupDirectory) is { } moved)
                {
                    changes.Add(new Change(group.Key, moved, null, sources));
                }
                else if (CommentOut(group.Key, sources, directory, backupDirectory, mainList) is { } backup)
                {
                    changes.Add(new Change(group.Key, null, backup, sources));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // z. B. Agent ohne root-Rechte: die Quelle bleibt stehen, der Patch-Job läuft mit Warnung weiter
            }
        }

        return changes;
    }

    /// <summary>Datei aus sources.list.d in den Sicherungsordner verschieben. Rückgabe: neuer Pfad, null = nicht erlaubt.</summary>
    public static string? Disable(string file, string directory = SourcesDirectory, string backupDirectory = BackupDirectory)
    {
        var full = Path.GetFullPath(file);
        if (!InDirectory(full, directory)
            || !File.Exists(full)
            || new FileInfo(full).LinkTarget is not null)
        {
            return null; // nur echte Dateien direkt in sources.list.d
        }

        var target = BackupPath(full, backupDirectory);
        File.Move(full, target);
        return target;
    }

    /// <summary>
    /// Die Zeilen der angegebenen Quellen in einer .list-Datei auskommentieren (mit Hinweiszeile darüber). Vorher
    /// legt AIOPatcher eine Kopie der Datei im Sicherungsordner ab. Rückgabe: Pfad der Kopie, null = nichts geändert.
    /// </summary>
    public static string? CommentOut(
        string file,
        IReadOnlyList<string> sources,
        string directory = SourcesDirectory,
        string backupDirectory = BackupDirectory,
        string mainList = MainList)
    {
        var full = Path.GetFullPath(file);
        if (!IsList(full)
            || (!InDirectory(full, directory) && !string.Equals(full, Path.GetFullPath(mainList), StringComparison.Ordinal))
            || !File.Exists(full)
            || new FileInfo(full).LinkTarget is not null)
        {
            return null; // nur echte .list-Dateien in sources.list.d oder die Hauptdatei
        }

        var wanted = sources.Select(NormalizeSource).ToList();
        var text = File.ReadAllText(full);
        var lines = text.Split('\n');
        var cr = text.Contains("\r\n", StringComparison.Ordinal) ? "\r" : "";
        var changed = false;

        for (var i = 0; i < lines.Length; i++)
        {
            if (ParseEntry(lines[i]) is not { } entry || !wanted.Any(s => Matches(entry, s)))
            {
                continue;
            }

            lines[i] = $"# disabled by AIOPatcher {DateTime.UtcNow:yyyy-MM-dd}: package source not reachable{cr}\n# {lines[i]}";
            changed = true;
        }

        if (!changed)
        {
            return null;
        }

        var backup = BackupPath(full, backupDirectory);
        File.Copy(full, backup);
        File.WriteAllText(full, string.Join('\n', lines));
        return backup;
    }

    private static string BackupPath(string full, string backupDirectory)
    {
        Directory.CreateDirectory(backupDirectory);
        return Path.Combine(backupDirectory, $"{Path.GetFileName(full)}.{DateTime.UtcNow:yyyyMMdd-HHmmss}");
    }

    private static bool IsList(string path) => path.EndsWith(".list", StringComparison.Ordinal);

    private static bool InDirectory(string file, string directory) =>
        string.Equals(Path.GetDirectoryName(Path.GetFullPath(file)), Path.GetFullPath(directory), StringComparison.Ordinal);

    /// <summary>Ganze Datei verschieben: nur unter sources.list.d und nur, wenn jeder Eintrag darin kaputt und keine Distributionsquelle ist.</summary>
    private static bool CanMove(string path, IReadOnlyList<Entry> entries, IReadOnlyList<string> broken, string directory) =>
        InDirectory(path, directory)
        && entries.Count > 0
        && entries.All(e => !IsProtected(e.Uri) && broken.Any(b => Matches(e, b)));

    private static List<(string Path, List<Entry> Entries)> ReadAll(string directory, string mainList)
    {
        var files = new List<(string Path, List<Entry> Entries)>();
        if (Directory.Exists(directory))
        {
            files.AddRange(Directory.EnumerateFiles(directory)
                .Where(f => IsList(f) || f.EndsWith(".sources", StringComparison.Ordinal))
                .Select(f => (f, Read(f))));
        }

        if (File.Exists(mainList))
        {
            files.Add((mainList, Read(mainList)));
        }

        return files;
    }

    private static List<Entry> Read(string path)
    {
        try
        {
            var text = File.ReadAllText(path);
            return path.EndsWith(".sources", StringComparison.Ordinal) ? ParseSources(text) : ParseList(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
