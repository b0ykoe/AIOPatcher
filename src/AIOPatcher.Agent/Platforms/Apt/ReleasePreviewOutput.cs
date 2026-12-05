using System.Globalization;
using System.Text.RegularExpressions;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Ausgabe des Probelaufs lesen: <c>apt-get -s full-upgrade</c>, gerechnet mit den Quellen des nächsten Releases.
/// Gezählt wird an den Zeilen "Inst" und "Remv" (die stehen so da, in jeder Sprache); aus der Summenzeile kommen nur
/// die zurückgehaltenen Pakete und die Größen, und die gibt apt unter LC_ALL=C auf Englisch aus (siehe
/// <see cref="Inventory.ProcessRunner"/>). Reine Textarbeit, damit die Zahlen ohne Linux prüfbar bleiben.
/// </summary>
public static partial class ReleasePreviewOutput
{
    /// <param name="KeptBack">"… and N not upgraded": Pakete, die apt nicht anfassen kann; -1 = keine Summenzeile.</param>
    /// <param name="DownloadBytes">"Need to get …"; 0 = nicht genannt.</param>
    /// <param name="DiskBytes">"After this operation …" (negativ, wenn Platz frei würde); 0 = nicht genannt.</param>
    /// <param name="Warnings">Zeilen, die jemand lesen sollte (Warnungen von apt, unerfüllte Abhängigkeiten).</param>
    public sealed record Changes(
        int Upgraded,
        int Installed,
        int Removed,
        int KeptBack,
        long DownloadBytes,
        long DiskBytes,
        IReadOnlyList<string> RemovedPackages,
        IReadOnlyList<string> Warnings);

    [GeneratedRegex(@"^Inst\s+(?<name>\S+)\s+(?:\[(?<current>[^\]]+)\]\s*)?\(")]
    private static partial Regex InstLine();

    [GeneratedRegex(@"^Remv\s+(?<name>\S+)")]
    private static partial Regex RemvLine();

    [GeneratedRegex(@"and\s+(?<kept>\d+)\s+not upgraded")]
    private static partial Regex NotUpgraded();

    [GeneratedRegex(@"Need to get\s+(?<size>[\d.,]+)\s*(?<unit>[kKMG]?B)")]
    private static partial Regex NeedToGet();

    [GeneratedRegex(@"After this operation,\s+(?<size>[\d.,]+)\s*(?<unit>[kKMG]?B)\s+(?:of\s+)?(?:additional\s+)?disk space will be (?<what>used|freed)")]
    private static partial Regex AfterOperation();

    public static Changes Parse(string output)
    {
        var upgraded = 0;
        var installed = 0;
        var removed = new List<string>();
        var keptBack = -1;
        long download = 0;
        long disk = 0;
        var warnings = new List<string>();

        var lines = output.Replace("\r", "").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (InstLine().Match(line) is { Success: true } inst)
            {
                // Ohne "[alte Version]" ist das Paket neu; mit ihr bekommt es eine neue Version.
                if (inst.Groups["current"].Success)
                {
                    upgraded++;
                }
                else
                {
                    installed++;
                }

                continue;
            }

            if (RemvLine().Match(line) is { Success: true } remv)
            {
                removed.Add(remv.Groups["name"].Value);
                continue;
            }

            if (keptBack < 0 && NotUpgraded().Match(line) is { Success: true } kept)
            {
                keptBack = int.Parse(kept.Groups["kept"].Value, CultureInfo.InvariantCulture);
            }

            if (download == 0 && NeedToGet().Match(line) is { Success: true } need)
            {
                download = Bytes(need.Groups["size"].Value, need.Groups["unit"].Value);
            }

            if (disk == 0 && AfterOperation().Match(line) is { Success: true } after)
            {
                disk = Bytes(after.Groups["size"].Value, after.Groups["unit"].Value)
                       * (after.Groups["what"].Value == "freed" ? -1 : 1);
            }

            // Die Warnung vor entfallenden essenziellen Paketen nennt sie in der nächsten, eingerückten Zeile.
            if (line.StartsWith("WARNING", StringComparison.OrdinalIgnoreCase) || line.StartsWith("W: ", StringComparison.Ordinal))
            {
                var detail = i + 1 < lines.Length && lines[i + 1].Length > 0 && char.IsWhiteSpace(lines[i + 1][0])
                    ? " " + lines[i + 1].Trim()
                    : "";
                warnings.Add((line.Trim() + detail).Trim());
            }
            else if (line.StartsWith("E: ", StringComparison.Ordinal) || line.Contains("unmet dependencies", StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(line.Trim());
            }
        }

        return new Changes(upgraded, installed, removed.Count, keptBack, download, disk,
            removed.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList(),
            warnings.Distinct(StringComparer.Ordinal).Take(10).ToList());
    }

    /// <summary>Größenangabe von apt: Zehnerpotenzen (kB = 1000 B), Tausendertrenner möglich.</summary>
    private static long Bytes(string size, string unit)
    {
        if (!double.TryParse(size.Replace(",", "", StringComparison.Ordinal), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return 0;
        }

        var factor = unit.ToUpperInvariant() switch
        {
            "KB" => 1_000d,
            "MB" => 1_000_000d,
            "GB" => 1_000_000_000d,
            _ => 1d,
        };
        return (long)(value * factor);
    }
}
