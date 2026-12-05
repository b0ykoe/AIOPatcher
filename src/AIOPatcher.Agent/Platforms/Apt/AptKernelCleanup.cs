using System.Text.RegularExpressions;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>Ein installiertes Kernelpaket mit eingebauter Version, z. B. "linux-image-6.8.0-45-generic" (ABI "6.8.0-45").</summary>
/// <param name="InstalledSizeKb">Belegter Platz laut dpkg (KiB).</param>
public sealed record KernelPackage(string Name, string Abi, long InstalledSizeKb);

/// <summary>
/// Was beim Aufräumen entfernt würde. <paramref name="Reason"/> gesetzt = nichts entfernen, der Grund steht im Log.
/// </summary>
public sealed record KernelCleanupPlan(
    IReadOnlyList<KernelPackage> Remove,
    IReadOnlyList<string> RemovedAbis,
    IReadOnlyList<string> KeptAbis,
    string? Reason = null)
{
    public long FreedKb => Remove.Sum(p => p.InstalledSizeKb);
}

/// <summary>
/// Wählt alte Kernelpakete zum Entfernen aus. Reine Logik ohne Prozessaufrufe, damit sie unter Windows testbar ist.
/// <para>
/// Grundsatz: der laufende Kernel (<c>uname -r</c>) und der neueste installierte bleiben immer. Metapakete
/// (<c>linux-image-generic</c>, <c>proxmox-kernel-6.8</c>) haben keine ABI-Version im Namen und werden nie angefasst.
/// </para>
/// </summary>
public static partial class AptKernelCleanup
{
    /// <summary>
    /// Kernelpaket mit ABI-Version im Namen: linux-image-6.8.0-45-generic, linux-image-unsigned-…, linux-headers-6.1.0-18-common,
    /// linux-modules-extra-…, proxmox-kernel-6.8.12-5-pve, pve-headers-5.15.158-2-pve. Ohne Version (Metapaket) passt nichts.
    /// </summary>
    [GeneratedRegex(@"^(?:linux|proxmox|pve)-(?:image|headers|modules|kernel|tools|cloud-tools|buildinfo)(?:-[a-z][a-z0-9+.]*)*?-(?<abi>\d+\.\d+(?:\.\d+)?-\d+)(?:-[a-z0-9+.-]+)?$")]
    private static partial Regex KernelPackageName();

    /// <summary>ABI am Anfang einer Kernel-Version: "6.8.0-45-generic" → "6.8.0-45", "6.8.12-5-pve" → "6.8.12-5".</summary>
    [GeneratedRegex(@"^(?<abi>\d+\.\d+(?:\.\d+)?-\d+)")]
    private static partial Regex ReleaseAbi();

    [GeneratedRegex(@"^(?<verb>Remv|Inst)\s+(?<name>\S+)")]
    private static partial Regex ActionLine();

    /// <summary>ABI-Version eines Paketnamens; null, wenn es kein versioniertes Kernelpaket ist.</summary>
    public static string? AbiOfPackage(string packageName) =>
        KernelPackageName().Match(packageName) is { Success: true } m ? m.Groups["abi"].Value : null;

    /// <summary>ABI-Version einer Kernel-Version (uname -r bzw. /proc/sys/kernel/osrelease); null, wenn unlesbar.</summary>
    public static string? AbiOfRelease(string? release) =>
        string.IsNullOrWhiteSpace(release) ? null
        : ReleaseAbi().Match(release.Trim()) is { Success: true } m ? m.Groups["abi"].Value : null;

    /// <summary>Ausgabe von <c>dpkg-query -W -f='${db:Status-Abbrev}\t${Package}\t${Installed-Size}\n'</c>: nur installierte Kernelpakete.</summary>
    public static IReadOnlyList<KernelPackage> ParseInstalled(string dpkgOutput)
    {
        var result = new List<KernelPackage>();
        foreach (var rawLine in dpkgOutput.Split('\n'))
        {
            var parts = rawLine.TrimEnd('\r').Split('\t');
            if (parts.Length < 2 || !parts[0].StartsWith("ii", StringComparison.Ordinal))
            {
                continue;
            }

            if (AbiOfPackage(parts[1]) is { } abi)
            {
                var size = parts.Length > 2 && long.TryParse(parts[2].Trim(), out var kb) ? kb : 0;
                result.Add(new KernelPackage(parts[1], abi, size));
            }
        }

        return result;
    }

    /// <summary>
    /// Welche Pakete dürfen weg? Der laufende und der neueste Kernel bleiben; kennt das System den laufenden Kernel
    /// nicht (z. B. im LXC-Container läuft der Kernel des Hosts), wird nichts entfernt.
    /// </summary>
    public static KernelCleanupPlan Plan(IReadOnlyList<KernelPackage> installed, string? runningRelease)
    {
        var abis = installed.Select(p => p.Abi).Distinct().OrderBy(a => a, KernelVersionComparer.Instance).ToList();
        if (abis.Count == 0)
        {
            return Nothing("No kernel packages with a version in their name are installed.");
        }

        var running = AbiOfRelease(runningRelease);
        if (running is null)
        {
            return Nothing("The running kernel version could not be read.");
        }

        if (!abis.Contains(running))
        {
            // Container (Kernel des Hosts) oder von Hand aufgeräumt: ohne das Paket des laufenden Kernels lässt sich
            // nicht sicher sagen, was noch gebraucht wird.
            return Nothing($"The running kernel {runningRelease} has no installed package on this host (a container uses the host's kernel).");
        }

        var keep = new HashSet<string>(StringComparer.Ordinal) { running, abis[^1] };
        var remove = installed.Where(p => !keep.Contains(p.Abi)).OrderBy(p => p.Name, StringComparer.Ordinal).ToList();
        return new KernelCleanupPlan(
            remove,
            remove.Select(p => p.Abi).Distinct().OrderBy(a => a, KernelVersionComparer.Instance).ToList(),
            keep.OrderBy(a => a, KernelVersionComparer.Instance).ToList());

        KernelCleanupPlan Nothing(string reason) => new([], [], [], reason);
    }

    /// <summary>
    /// Prüft die Simulation (<c>apt-get -s purge …</c>): entfernt werden dürfen nur die geplanten Pakete und weitere
    /// Kernelpakete derselben alten Versionen. Rückgabe null = in Ordnung, sonst der Grund zum Abbrechen.
    /// </summary>
    public static string? CheckSimulation(KernelCleanupPlan plan, string simulationOutput)
    {
        var planned = plan.Remove.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var removable = plan.RemovedAbis.ToHashSet(StringComparer.Ordinal);
        var foreign = new List<string>();
        var installs = new List<string>();

        foreach (var rawLine in simulationOutput.Split('\n'))
        {
            var match = ActionLine().Match(rawLine.TrimEnd('\r'));
            if (!match.Success)
            {
                continue;
            }

            var name = match.Groups["name"].Value;
            if (match.Groups["verb"].Value == "Inst")
            {
                installs.Add(name);
            }
            else if (!planned.Contains(name) && !(AbiOfPackage(name) is { } abi && removable.Contains(abi)))
            {
                foreign.Add(name);
            }
        }

        if (foreign.Count > 0)
        {
            return $"apt would also remove packages that are not old kernels: {string.Join(", ", foreign.Distinct().Order(StringComparer.Ordinal))}.";
        }

        return installs.Count > 0
            ? $"apt would install packages while removing old kernels: {string.Join(", ", installs.Distinct().Order(StringComparer.Ordinal))}."
            : null;
    }

    /// <summary>Platzangabe fürs Log: KiB aus dpkg als MB bzw. GB.</summary>
    /// <summary>Größe für einen englischen Text: Dezimaltrenner immer ein Punkt, egal welche Sprache der Host hat.</summary>
    public static string FormatSize(long kilobytes) =>
        kilobytes >= 1024L * 1024
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{kilobytes / 1024d / 1024d:0.0} GB")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{Math.Max(kilobytes, 0) / 1024d:0} MB");
}
