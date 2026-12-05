using AIOPatcher.Agent.Inventory;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Sammelt die Eingaben für <see cref="ReleaseReadiness.Evaluate"/> vom laufenden System. Liest ausschließlich: keine
/// Paketlisten-Aktualisierung, keine Änderung an Quellen, keine debconf-Werte gesetzt. Einzelne Prüfungen dürfen
/// scheitern (Befehl fehlt, keine Rechte); sie landen dann als Hinweis im Bericht, statt den Check abzubrechen.
/// </summary>
public static class ReleaseReadinessCheck
{
    private static readonly TimeSpan Short = TimeSpan.FromSeconds(30);

    /// <summary>do-release-upgrade -c fragt die Meta-Release-Datei im Netz ab; dafür etwas mehr Zeit.</summary>
    private static readonly TimeSpan Network = TimeSpan.FromSeconds(60);

    public static bool Available => OperatingSystem.IsLinux() && (File.Exists("/usr/bin/dpkg") || File.Exists("/usr/bin/apt-get"));

    /// <param name="includePrerelease">
    /// Kanal "prerelease": auch Debian testing bzw. die Ubuntu-Entwicklungsversion als nächstes Release nennen. Sonst nur
    /// erschienene, stabile Releases.
    /// </param>
    public static async Task<ReleaseReadinessReport> CollectAsync(Action<string> log, bool includePrerelease, CancellationToken ct)
    {
        var errors = new List<string>();
        var osRelease = ReadOsRelease();
        var distro = osRelease.GetValueOrDefault("ID")?.Trim().ToLowerInvariant();
        var codename = osRelease.GetValueOrDefault("VERSION_CODENAME")?.Trim();
        var versionId = osRelease.GetValueOrDefault("VERSION_ID")?.Trim();
        var proxmox = File.Exists("/usr/bin/pveversion");
        var container = IsContainer();

        log($"[agent] Checking upgrade readiness: {distro ?? "unknown"} {versionId ?? ""} ({codename ?? "no codename"}), " +
            (includePrerelease ? "including pre-releases." : "stable releases only."));

        // Nächstes Release: Ubuntu weiß es selbst, für Debian steht die Reihenfolge in den Contracts.
        string? target = null;
        var prerelease = false;
        var upgraderAvailable = true;
        if (proxmox)
        {
            target = null; // Proxmox hat seinen eigenen Pfad; AIOPatcher nennt hier kein Ziel
        }
        else if (distro == "ubuntu")
        {
            upgraderAvailable = File.Exists("/usr/bin/do-release-upgrade");
            if (upgraderAvailable)
            {
                target = await UbuntuNextReleaseAsync(["-c"], errors, ct);
                if (target is null && includePrerelease)
                {
                    // Schon auf dem neuesten stabilen Release: kommt danach eine Entwicklungsversion? (-d nimmt das nächste
                    // Release überhaupt; hätte es ein stabiles gegeben, hätte schon -c es genannt.)
                    target = await UbuntuNextReleaseAsync(["-c", "-d"], errors, ct);
                    prerelease = target is not null;
                }
            }
        }
        else if (distro == "debian")
        {
            target = DistroReleases.NextDebian(codename, includePrerelease);
            prerelease = DistroReleases.IsDebianPrerelease(target);
        }

        // --- Zustand der Paketverwaltung ------------------------------------------------------------
        var holds = new List<string>();
        if (await TryRunAsync("apt-mark", ["showhold"], Short, ct) is { Success: true } hold)
        {
            holds = ReleaseReadiness.ParseHolds(hold.StandardOutput);
        }
        else
        {
            errors.Add("apt-mark showhold could not be run: held packages were not checked.");
        }

        var brokenPackages = new List<string>();
        if (await TryRunAsync("dpkg", ["--audit"], Short, ct) is { } audit)
        {
            brokenPackages = ReleaseReadiness.ParseAudit(audit.StandardOutput);
        }
        else
        {
            errors.Add("dpkg --audit could not be run: half-configured packages were not checked.");
        }

        // Offene Updates aus der Simulation (ohne apt-get update: der Update-Scan hält die Listen schon frisch)
        var pending = 0;
        if (await TryRunAsync("apt-get", ["-s", "-o", "Debug::NoLocking=1", "dist-upgrade"], Short, ct) is { Success: true } simulation)
        {
            pending = AptOutputParser.Parse(simulation.StandardOutput).Count(u => u.CurrentVersion is not null);
        }
        else
        {
            errors.Add("apt-get -s dist-upgrade could not be run: pending updates were not checked.");
        }

        // --- Platz ----------------------------------------------------------------------------------
        var (rootFree, bootFree) = FreeSpace(container, errors);

        // --- Fremdquellen und heikle Dienste --------------------------------------------------------
        var foreign = ReleaseReadiness.ForeignSourcesFor(ReadSourceEntries(), codename);

        var risky = new List<string>();
        if (await TryRunAsync("dpkg-query", ["-W", "-f=${db:Status-Abbrev}\t${Package}\n"], Short, ct) is { } query && query.StandardOutput.Length > 0)
        {
            var installed = query.StandardOutput.Split('\n')
                .Select(l => l.Split('\t'))
                .Where(p => p.Length >= 2 && p[0].StartsWith("ii", StringComparison.Ordinal))
                .Select(p => p[1]);
            risky = ReleaseReadiness.RiskyPackagesIn(installed);
        }
        else
        {
            errors.Add("dpkg-query could not be run: services with their own migration step were not checked.");
        }

        // --- GRUB (nur BIOS-Boot auf echtem Blech bzw. VM) ------------------------------------------
        var grubPc = !container && Directory.Exists("/boot") && await IsInstalledAsync("grub-pc", ct);
        List<string> grubDevices = [];
        List<string> missingDevices = [];
        if (grubPc)
        {
            if (await TryRunPrivilegedAsync("debconf-show", ["grub-pc"], Short, ct) is { Success: true } debconf)
            {
                grubDevices = ReleaseReadiness.ParseGrubDevices(debconf.StandardOutput);
                missingDevices = grubDevices.Where(d => !DeviceExists(d)).ToList();
            }
            else
            {
                errors.Add("debconf-show grub-pc could not be read: whether GRUB has a valid install device was not checked.");
            }
        }

        var report = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(
            distro, codename, versionId, target,
            holds, brokenPackages, pending,
            RebootDetector.IsRebootRequired(ReadFirstLine("/proc/sys/kernel/osrelease")),
            rootFree, bootFree,
            foreign, BrokenSources: null, risky,
            grubDevices, missingDevices, grubPc,
            proxmox, container, upgraderAvailable, errors, prerelease), DateTime.UtcNow);

        foreach (var finding in report.Findings)
        {
            log($"[agent] {finding.Severity}: {finding.Code}{(finding.Detail is null ? "" : $" – {finding.Detail}")}");
        }

        return report;
    }

    /// <summary>
    /// Ubuntu: nächstes Release laut do-release-upgrade (Meta-Release-Datei im Netz). Mit "-d" auch die
    /// Entwicklungsversion. Null = keins, Fehler landen als Hinweis in <paramref name="errors"/>.
    /// </summary>
    private static async Task<string?> UbuntuNextReleaseAsync(string[] arguments, List<string> errors, CancellationToken ct)
    {
        var command = "do-release-upgrade " + string.Join(' ', arguments);
        if (await TryRunAsync("/usr/bin/do-release-upgrade", arguments, Network, ct) is not { } check)
        {
            errors.Add($"{command} could not be run: the next release could not be determined.");
            return null;
        }

        var target = ReleaseReadiness.ParseReleaseUpgradeCheck(check.StandardOutput + "\n" + check.StandardError);
        if (target is null && check.ExitCode is not (0 or 1))
        {
            errors.Add($"{command} failed (exit {check.ExitCode}): the next release could not be determined.");
        }

        return target;
    }

    /// <summary>Freier Platz in "/" und – nur wenn es eine eigene Partition ist – in "/boot".</summary>
    private static (long? Root, long? Boot) FreeSpace(bool container, List<string> errors)
    {
        try
        {
            var drives = DriveInfo.GetDrives().Where(d => d.IsReady).ToList();
            var root = drives.FirstOrDefault(d => d.Name == "/")?.AvailableFreeSpace;
            // /boot nur als eigener Mountpunkt; sonst zählt es schon zu "/" und ein zweiter Befund wäre irreführend
            var boot = container ? null : drives.FirstOrDefault(d => d.Name is "/boot" or "/boot/")?.AvailableFreeSpace;
            return (root, boot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            errors.Add($"Free space could not be determined: {ex.Message}");
            return (null, null);
        }
    }

    /// <summary>Alle Quelleneinträge unter /etc/apt mit ihrer Datei (.list und .sources, dazu die Hauptdatei).</summary>
    internal static List<(string File, AptSources.Entry Entry)> ReadSourceEntries()
    {
        var entries = new List<(string, AptSources.Entry)>();
        var files = new List<string>();
        try
        {
            if (Directory.Exists(AptSources.SourcesDirectory))
            {
                files.AddRange(Directory.EnumerateFiles(AptSources.SourcesDirectory)
                    .Where(f => f.EndsWith(".list", StringComparison.Ordinal) || f.EndsWith(".sources", StringComparison.Ordinal)));
            }

            if (File.Exists(AptSources.MainList))
            {
                files.Add(AptSources.MainList);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return entries;
        }

        foreach (var file in files)
        {
            try
            {
                var text = File.ReadAllText(file);
                var parsed = file.EndsWith(".sources", StringComparison.Ordinal) ? AptSources.ParseSources(text) : AptSources.ParseList(text);
                entries.AddRange(parsed.Select(e => (file, e)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // eine unlesbare Datei macht den Check nicht wertlos
            }
        }

        return entries;
    }

    /// <summary>Gerät aus grub-pc/install_devices: Pfad oder /dev/disk/by-id-Verweis.</summary>
    private static bool DeviceExists(string device)
    {
        try
        {
            return File.Exists(device) || Directory.Exists(device);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return true; // im Zweifel nicht als Blocker melden
        }
    }

    private static async Task<bool> IsInstalledAsync(string package, CancellationToken ct) =>
        await TryRunAsync("dpkg-query", ["-W", "-f=${db:Status-Abbrev}", package], Short, ct)
            is { Success: true } result && result.StandardOutput.StartsWith("ii", StringComparison.Ordinal);

    /// <summary>LXC, Docker und andere Container: kein eigener Kernel, kein /boot, kein GRUB.</summary>
    private static bool IsContainer() =>
        File.Exists("/run/systemd/container")
        || File.Exists("/.dockerenv")
        || Directory.Exists("/proc/vz") && !Directory.Exists("/proc/bc");

    private static async Task<ProcessResult?> TryRunAsync(string file, string[] args, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            return await ProcessRunner.RunAsync(file, args, timeout, ct);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Task<ProcessResult?> TryRunPrivilegedAsync(string file, string[] args, TimeSpan timeout, CancellationToken ct) =>
        Environment.IsPrivilegedProcess
            ? TryRunAsync(file, args, timeout, ct)
            : TryRunAsync("sudo", ["-n", file, .. args], timeout, ct);

    internal static Dictionary<string, string> ReadOsRelease()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        var path = File.Exists("/etc/os-release") ? "/etc/os-release" : "/usr/lib/os-release";
        if (!File.Exists(path))
        {
            return result;
        }

        try
        {
            foreach (var line in File.ReadAllLines(path))
            {
                var index = line.IndexOf('=');
                if (index > 0)
                {
                    result[line[..index]] = line[(index + 1)..].Trim().Trim('"');
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // dann eben ohne
        }

        return result;
    }

    private static string? ReadFirstLine(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadLines(path).FirstOrDefault()?.Trim() : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
