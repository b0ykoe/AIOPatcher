namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Prüfregeln für das Aufräumen nach einem Release-Upgrade (<c>apt --purge autoremove</c>). Reine Logik ohne
/// Prozessaufrufe, damit sie ohne Linux prüfbar bleibt.
///
/// <para>
/// autoremove geht nach der Markierung "automatisch installiert", und die ist nach einem Release-Wechsel nicht
/// immer richtig: Ein falsch markiertes Paket wäre weg, und bei <c>openssh-server</c> oder dem laufenden Kernel wäre
/// der Host damit unerreichbar oder nicht mehr bootfähig. Deshalb wird die Simulation vorher gelesen und bei allem
/// abgebrochen, was mehr als ein Überbleibsel ist.
/// </para>
/// </summary>
public static class AptCleanup
{
    /// <summary>
    /// Pakete, die autoremove nie entfernen darf, auch wenn apt sie für unbenötigt hält: Ohne sie kommt der Host
    /// nicht hoch (Kernel, Bootloader, init) oder ist nicht mehr erreichbar (SSH, Agent, Netzkonfiguration).
    /// </summary>
    public static readonly string[] Protected =
    [
        "openssh-server",
        "systemd",
        "systemd-sysv",
        "init",
        "sudo",
        "aiopatcher-agent",
        "ifupdown",
        "netplan.io",
        "systemd-networkd",
        "network-manager",
        "qemu-guest-agent",
    ];

    /// <summary>Präfixe, die nie weggeräumt werden (Bootloader und was den Kernel einrichtet).</summary>
    private static readonly string[] ProtectedPrefixes = ["grub", "shim", "systemd-boot", "linux-base"];

    /// <summary>
    /// Kernel-Familien. Ein Paket daraus <em>ohne</em> eigene Version im Namen ist ein Metapaket
    /// ("linux-image-amd64", "proxmox-kernel-6.8") und sichert den Nachschub an Kerneln: Es darf nie weg. Die
    /// versionierten Pakete dagegen sind die alten Kernel, und die wegzuräumen ist ja der Zweck – bis auf den, der
    /// gerade läuft.
    /// </summary>
    private static readonly string[] KernelFamilies =
        ["linux-image", "linux-headers", "linux-modules", "linux-tools", "proxmox-kernel", "proxmox-headers", "pve-kernel", "pve-headers"];

    /// <summary>
    /// Darf das laufen, was die Simulation von <c>apt-get -s --purge autoremove</c> zeigt? null = ja, sonst der
    /// Grund, warum nicht.
    /// </summary>
    /// <param name="simulation">Ausgabe der Simulation.</param>
    /// <param name="runningKernelAbi">ABI des laufenden Kernels (siehe <see cref="AptKernelCleanup.AbiOfRelease"/>).</param>
    public static string? Problem(string simulation, string? runningKernelAbi)
    {
        var changes = ReleasePreviewOutput.Parse(simulation);

        // autoremove installiert nichts. Täte es das, hätte apt etwas anderes vor als Aufräumen.
        if (changes.Installed + changes.Upgraded > 0)
        {
            return $"apt would not only remove packages but also install or upgrade {changes.Installed + changes.Upgraded} of them; that is not a cleanup.";
        }

        if (changes.Warnings.FirstOrDefault(w => w.Contains("essential", StringComparison.OrdinalIgnoreCase)) is { } essential)
        {
            return $"apt warns about essential packages: {essential}";
        }

        if (changes.RemovedPackages.Where(IsProtected).ToList() is { Count: > 0 } protectedPackages)
        {
            return $"these packages must not be removed automatically: {string.Join(", ", protectedPackages)}";
        }

        if (runningKernelAbi is { Length: > 0 }
            && changes.RemovedPackages.FirstOrDefault(p => AptKernelCleanup.AbiOfPackage(p) == runningKernelAbi) is { } running)
        {
            return $"{running} belongs to the running kernel ({runningKernelAbi}) and has to stay.";
        }

        return null;
    }

    /// <summary>Gehört dieses Paket zu denen, die nie automatisch entfernt werden?</summary>
    public static bool IsProtected(string package) =>
        Protected.Contains(package, StringComparer.Ordinal)
        || ProtectedPrefixes.Any(p => package.StartsWith(p, StringComparison.Ordinal))
        || IsKernelMetaPackage(package);

    /// <summary>Kernelpaket ohne eigene Version im Namen, also das Metapaket der Familie.</summary>
    private static bool IsKernelMetaPackage(string package) =>
        KernelFamilies.Any(p => package.StartsWith(p, StringComparison.Ordinal)) && AptKernelCleanup.AbiOfPackage(package) is null;
}
