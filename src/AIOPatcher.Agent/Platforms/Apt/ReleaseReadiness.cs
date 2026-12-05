using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Bereitschaft für das nächste Distro-Release (Debian/Ubuntu). Reine Auswertung: <see cref="Evaluate"/> bekommt alles
/// Gelesene als <see cref="Inputs"/> und entscheidet nur. Das Einsammeln steht in <see cref="ReleaseReadinessCheck"/>,
/// damit die Regeln ohne Linux testbar bleiben.
/// </summary>
public static class ReleaseReadiness
{
    /// <summary>Weniger freier Platz im Wurzeldateisystem: das Upgrade lädt erst alle Pakete herunter.</summary>
    public const long RootBlockerBytes = 3L * 1024 * 1024 * 1024;
    public const long RootWarningBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>/boot als eigene Partition: der neue Kernel (und der alte daneben) braucht Platz.</summary>
    public const long BootBlockerBytes = 200L * 1024 * 1024;
    public const long BootWarningBytes = 500L * 1024 * 1024;

    /// <summary>Fremd-Paketquelle, deren Suite auf das laufende Release zeigt.</summary>
    /// <param name="Source">"URI Suite", z. B. "https://download.docker.com/linux/debian bookworm".</param>
    /// <param name="File">Datei unter /etc/apt, in der sie steht.</param>
    /// <param name="Blocks">
    /// Die Suite ist das Release selbst ("bookworm") oder eine seiner Varianten ("bookworm-updates"). AIOPatcher
    /// stellt nur die Quellen der Distribution um, und der Upgrade bricht ab, solange eine solche Quelle übrig ist
    /// (siehe <see cref="DistroUpgrade"/>). Eine Suite, die den Codename nur enthält ("bookworm2024"), bleibt ein
    /// Hinweis.
    /// </param>
    public sealed record ForeignSource(string Source, string? File, bool Blocks = false);

    /// <param name="TargetName">Nächstes Release laut Host (Debian: Codename, Ubuntu: Ausgabe von do-release-upgrade -c).</param>
    /// <param name="PendingUpdates">Offene Updates im laufenden Release (erst voll patchen, dann upgraden).</param>
    /// <param name="RootFreeBytes">Freier Platz in "/"; null = nicht ermittelbar.</param>
    /// <param name="BootFreeBytes">Freier Platz in "/boot", nur wenn es eine eigene Partition ist; sonst null.</param>
    /// <param name="GrubDevices">grub-pc/install_devices laut debconf; leer = nichts eingetragen.</param>
    /// <param name="MissingGrubDevices">Davon die, die es auf dem Host nicht (mehr) gibt.</param>
    /// <param name="GrubPcInstalled">grub-pc ist installiert (BIOS-Boot); bei EFI ist install_devices ohne Belang.</param>
    /// <param name="IsContainer">LXC/Docker: kein eigener Kernel, kein /boot, kein GRUB.</param>
    /// <param name="UpgraderAvailable">Ubuntu: do-release-upgrade ist vorhanden.</param>
    /// <param name="CheckErrors">Was nicht geprüft werden konnte (Befehl fehlt, keine Rechte, Zeitüberschreitung).</param>
    /// <param name="TargetIsPrerelease">Das Ziel ist Debian testing bzw. die Ubuntu-Entwicklungsversion (Kanal "prerelease").</param>
    public sealed record Inputs(
        string? DistroId = null,
        string? Codename = null,
        string? VersionId = null,
        string? TargetName = null,
        IReadOnlyList<string>? HeldPackages = null,
        IReadOnlyList<string>? BrokenPackages = null,
        int PendingUpdates = 0,
        bool RebootPending = false,
        long? RootFreeBytes = null,
        long? BootFreeBytes = null,
        IReadOnlyList<ForeignSource>? ForeignSources = null,
        IReadOnlyList<BrokenAptSource>? BrokenSources = null,
        IReadOnlyList<string>? RiskyPackages = null,
        IReadOnlyList<string>? GrubDevices = null,
        IReadOnlyList<string>? MissingGrubDevices = null,
        bool GrubPcInstalled = false,
        bool IsProxmox = false,
        bool IsContainer = false,
        bool UpgraderAvailable = true,
        IReadOnlyList<string>? CheckErrors = null,
        bool TargetIsPrerelease = false);

    /// <summary>Alle Regeln. Reihenfolge der Befunde: Blocker, dann Hinweise, dann Infos.</summary>
    public static ReleaseReadinessReport Evaluate(Inputs input, DateTime nowUtc)
    {
        var findings = new List<ReadinessFinding>();
        var method = MethodFor(input);
        // Proxmox: kein Ziel nennen. Der Host ist zwar ein Debian, aber "bookworm → trixie" würde suggerieren, man
        // käme mit apt dorthin; dort gilt die Anleitung der Distribution samt eigenem Prüfskript.
        var target = method is ReleaseReadinessReport.Methods.None or ReleaseReadinessReport.Methods.Proxmox ? null : input.TargetName;

        void Add(string code, ReadinessSeverity severity, string? detail = null) => findings.Add(new ReadinessFinding(code, severity, detail));

        // --- Pfad und Besonderheiten des Hosts -------------------------------------------------------
        if (input.IsProxmox)
        {
            Add(ReadinessCodes.Proxmox, ReadinessSeverity.Warning,
                "Run the distribution's own upgrade check (pve8to9 or pbs3to4) and follow the upgrade guide; AIOPatcher does not upgrade Proxmox hosts.");
        }
        else if (method == ReleaseReadinessReport.Methods.None)
        {
            Add(ReadinessCodes.UnknownDistro, ReadinessSeverity.Info,
                $"{input.DistroId ?? "unknown"} {input.VersionId ?? ""}".Trim() + ": no upgrade path known. Only Debian and Ubuntu are checked.");
        }

        var prerelease = target is not null && input.TargetIsPrerelease;
        if (prerelease)
        {
            var kind = input.DistroId == "ubuntu" ? "the Ubuntu development release" : "Debian testing";
            Add(ReadinessCodes.Prerelease, ReadinessSeverity.Warning,
                $"{target} is {kind}, not a stable release yet. It is listed because the release channel includes pre-releases; " +
                "upgrade test systems only, and expect breakage until it is released.");
        }

        if (input.IsContainer)
        {
            Add(ReadinessCodes.Container, ReadinessSeverity.Info,
                "Container without its own kernel: no /boot and no GRUB to check. Upgrade it like the host it runs on, and snapshot it first.");
        }

        if (input.DistroId == "ubuntu" && !input.UpgraderAvailable)
        {
            Add(ReadinessCodes.UpgraderMissing, ReadinessSeverity.Blocker,
                "do-release-upgrade is missing. Install ubuntu-release-upgrader-core; it is the only supported way to upgrade Ubuntu.");
        }

        // --- Zustand der Paketverwaltung -------------------------------------------------------------
        if (input.BrokenPackages is { Count: > 0 } broken)
        {
            Add(ReadinessCodes.BrokenPackages, ReadinessSeverity.Blocker,
                $"{broken.Count} package(s) half-installed or half-configured: {Join(broken)}. Fix with \"dpkg --configure -a\" or \"apt-get -f install\" first.");
        }

        if (input.HeldPackages is { Count: > 0 } held)
        {
            Add(ReadinessCodes.HeldPackages, ReadinessSeverity.Blocker,
                $"{held.Count} package(s) on hold: {Join(held)}. A release upgrade cannot resolve dependencies around them; release the holds (apt-mark unhold) or decide per package.");
        }

        if (input.PendingUpdates > 0)
        {
            Add(ReadinessCodes.PendingUpdates, ReadinessSeverity.Blocker,
                $"{input.PendingUpdates} update(s) pending in the running release. Install everything first, then upgrade.");
        }

        if (input.RebootPending)
        {
            Add(ReadinessCodes.RebootPending, ReadinessSeverity.Blocker,
                "A reboot is pending. Upgrade only with the new kernel actually running, otherwise the running kernel and the installed modules drift apart.");
        }

        if (input.BrokenSources is { Count: > 0 } brokenSources)
        {
            var permanent = brokenSources.Count(s => s.Permanent);
            Add(ReadinessCodes.BrokenSources, permanent > 0 ? ReadinessSeverity.Blocker : ReadinessSeverity.Warning,
                $"{brokenSources.Count} package source(s) could not be loaded: {Join(brokenSources.Select(s => s.Source).ToList())}.");
        }

        // --- Platz ----------------------------------------------------------------------------------
        if (input.RootFreeBytes is { } root)
        {
            if (root < RootBlockerBytes)
            {
                Add(ReadinessCodes.DiskRoot, ReadinessSeverity.Blocker, $"Only {Size(root)} free in /. Plan for at least {Size(RootWarningBytes)}: the upgrade downloads every package before installing it.");
            }
            else if (root < RootWarningBytes)
            {
                Add(ReadinessCodes.DiskRoot, ReadinessSeverity.Warning, $"{Size(root)} free in /. That can be tight; {Size(RootWarningBytes)} is comfortable. \"apt-get clean\" frees the package cache.");
            }
        }

        if (input.BootFreeBytes is { } boot)
        {
            if (boot < BootBlockerBytes)
            {
                Add(ReadinessCodes.DiskBoot, ReadinessSeverity.Blocker, $"Only {Size(boot)} free in /boot. Remove old kernels first (the patch job can do that), otherwise the new kernel does not fit.");
            }
            else if (boot < BootWarningBytes)
            {
                Add(ReadinessCodes.DiskBoot, ReadinessSeverity.Warning, $"{Size(boot)} free in /boot. Two kernels plus initrd need roughly {Size(BootWarningBytes)}.");
            }
        }

        // --- Bootfähigkeit nach dem Upgrade ---------------------------------------------------------
        if (input.GrubPcInstalled && !input.IsContainer)
        {
            if (input.GrubDevices is null or { Count: 0 })
            {
                Add(ReadinessCodes.GrubDevice, ReadinessSeverity.Blocker,
                    "GRUB (BIOS boot) has no install device configured (grub-pc/install_devices is empty). The upgrade runs unattended and will not ask, so GRUB is not written and the host does not come back. Set it with \"dpkg-reconfigure grub-pc\".");
            }
            else if (input.MissingGrubDevices is { Count: > 0 } missing)
            {
                Add(ReadinessCodes.GrubDevice, ReadinessSeverity.Blocker,
                    $"GRUB is configured for a device that does not exist: {Join(missing)}. Correct it with \"dpkg-reconfigure grub-pc\", otherwise the host does not boot after the upgrade.");
            }
        }

        // --- Nacharbeit, die ein Mensch entscheiden muss --------------------------------------------
        if (input.ForeignSources is { Count: > 0 } foreign)
        {
            // Auf dem Debian-Weg ist das kein Hinweis, sondern das Ende: AIOPatcher stellt nur die Quellen der
            // Distribution um und bricht ab, solange eine andere auf das alte Release zeigt. Das muss hier stehen,
            // sonst gilt der Host als bereit, der Server legt einen Snapshot an und der Auftrag wird abgelehnt.
            var blocking = method == ReleaseReadinessReport.Methods.Apt && target is not null
                ? foreign.Where(f => f.Blocks).ToList()
                : [];
            Add(ReadinessCodes.ThirdPartySources, blocking.Count > 0 ? ReadinessSeverity.Blocker : ReadinessSeverity.Warning,
                blocking.Count > 0
                    ? $"{blocking.Count} third-party package source(s) still point at \"{input.Codename}\": {Join(blocking.Select(f => f.Source).ToList())}. " +
                      $"AIOPatcher switches only Debian's own sources, so the upgrade would stop before it changes anything. " +
                      $"Point them at {target} or disable them; the dry run says which of them already offer {target}."
                    : $"{foreign.Count} third-party package source(s) point at \"{input.Codename}\": {Join(foreign.Select(f => f.Source).ToList())}. " +
                      "Point them at the new release before upgrading, or the upgrade holds their packages back.");
        }

        if (input.RiskyPackages is { Count: > 0 } risky)
        {
            Add(ReadinessCodes.RiskyServices, ReadinessSeverity.Warning,
                $"These services change major version with the release and need their own migration step: {Join(risky)}. " +
                "Plan it (and a backup of the data) before the upgrade, not after.");
        }

        if (input.CheckErrors is { Count: > 0 } errors)
        {
            foreach (var error in errors.Take(5))
            {
                Add(ReadinessCodes.CheckFailed, ReadinessSeverity.Info, error);
            }
        }

        var sorted = findings
            .OrderBy(f => f.Severity)
            .ThenBy(f => f.Code, StringComparer.Ordinal)
            .ToList();
        return new ReleaseReadinessReport(input.DistroId, input.Codename, input.VersionId, target, method, target is not null, sorted, nowUtc, prerelease);
    }

    /// <summary>Welcher Weg führt zum nächsten Release?</summary>
    private static string MethodFor(Inputs input) => input switch
    {
        { IsProxmox: true } => ReleaseReadinessReport.Methods.Proxmox,
        { DistroId: "ubuntu" } => ReleaseReadinessReport.Methods.DoReleaseUpgrade,
        { DistroId: "debian" } => ReleaseReadinessReport.Methods.Apt,
        _ => ReleaseReadinessReport.Methods.None,
    };

    /// <summary>Kurzfassung für die Zusammenfassung des Auftrags.</summary>
    public static string Summarize(ReleaseReadinessReport report)
    {
        if (!report.UpgradeAvailable)
        {
            return report.Method == ReleaseReadinessReport.Methods.None
                ? "No upgrade path known for this system."
                : $"{report.Codename ?? report.VersionId ?? "This release"} is the newest known release.";
        }

        var blockers = report.Blockers;
        var warnings = report.Warnings;
        var state = blockers > 0 ? $"{blockers} blocker(s)" : "ready";
        return $"{report.TargetName}{(report.TargetIsPrerelease ? " (pre-release)" : "")} available, {state}" + (warnings > 0 ? $", {warnings} note(s)." : ".");
    }

    // --- Teilauswertungen (einzeln testbar) ---------------------------------------------------------

    /// <summary>Ausgabe von <c>apt-mark showhold</c>: ein Paketname je Zeile.</summary>
    public static List<string> ParseHolds(string output) =>
        output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l.Length > 0 && !l.StartsWith('#') && !l.Contains(' '))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Ausgabe von <c>dpkg --audit</c>: Absätze mit einer Erklärung, darunter eingerückt die Pakete. Je dpkg-Version
    /// anders formatiert, deshalb nur die eingerückten Zeilen nehmen und das erste Wort als Paketnamen.
    /// </summary>
    public static List<string> ParseAudit(string output) =>
        output.Split('\n')
            .Where(l => l.Length > 0 && char.IsWhiteSpace(l[0]))
            .Select(l => l.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault())
            .OfType<string>()
            .Where(p => p.Length > 0 && !p.EndsWith(':') && p.All(c => char.IsLetterOrDigit(c) || c is '-' or '.' or '+' or ':'))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Ausgabe von <c>do-release-upgrade -c</c>. Interessant ist nur die Zeile "New release '24.04.3 LTS' available.";
    /// alles andere (kein neues Release, Entwicklungsversion) heißt: nichts zu holen.
    /// </summary>
    public static string? ParseReleaseUpgradeCheck(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith("New release", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var start = trimmed.IndexOf('\'');
            var end = start >= 0 ? trimmed.IndexOf('\'', start + 1) : -1;
            if (end > start + 1)
            {
                return trimmed[(start + 1)..end];
            }
        }

        return null;
    }

    /// <summary>
    /// Ausgabe von <c>debconf-show grub-pc</c>: Zeilen wie "* grub-pc/install_devices: /dev/sda, /dev/sdb".
    /// Rückgabe: die eingetragenen Geräte (leer = keins eingetragen).
    /// </summary>
    public static List<string> ParseGrubDevices(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.TrimStart('*', ' ', '\t');
            if (!trimmed.StartsWith("grub-pc/install_devices:", StringComparison.Ordinal))
            {
                continue;
            }

            return trimmed["grub-pc/install_devices:".Length..]
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(d => d.Length > 0)
                .ToList();
        }

        return [];
    }

    /// <summary>
    /// Fremdquellen, deren Suite den laufenden Codename enthält (z. B. "bookworm", "jammy-updates"). Quellen der
    /// Distribution selbst stellt der Upgrade-Weg um, die bleiben außen vor.
    /// </summary>
    public static List<ForeignSource> ForeignSourcesFor(IEnumerable<(string File, AptSources.Entry Entry)> entries, string? codename)
    {
        if (string.IsNullOrWhiteSpace(codename))
        {
            return [];
        }

        return entries
            .Where(e => !AptSources.IsProtected(e.Entry.Uri)
                        && e.Entry.Suite.Contains(codename, StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Entry.Source, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ForeignSource(g.Key, g.First().File, g.Any(e => PointsAtRelease(e.Entry.Suite, codename))))
            .OrderBy(f => f.Source, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// Zeigt diese Suite auf das Release selbst? Also "bookworm" oder eine seiner Varianten ("bookworm-updates",
    /// "bookworm-pgdg"). Genau daran entscheidet der Upgrade, ob er abbricht, und genau danach stellt er Quellen um –
    /// eine Wahrheit für beide Seiten.
    /// </summary>
    public static bool PointsAtRelease(string suite, string codename) =>
        suite.Equals(codename, StringComparison.Ordinal) || suite.StartsWith(codename + "-", StringComparison.Ordinal);

    /// <summary>
    /// Pakete, deren Nutzdaten beim Release-Wechsel eine eigene Migration brauchen: Datenbanken (eigene Cluster je
    /// Major-Version), PHP-FPM (Pool-Konfiguration je Version) und Samba als Domänencontroller.
    /// </summary>
    public static List<string> RiskyPackagesIn(IEnumerable<string> installedPackages)
    {
        var found = new List<string>();
        foreach (var package in installedPackages.Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            var risky = package.StartsWith("postgresql-", StringComparison.Ordinal) && char.IsDigit(package["postgresql-".Length..].FirstOrDefault())
                        || package is "mariadb-server" or "mysql-server" or "percona-server-server" or "samba-ad-dc"
                        || package.StartsWith("php", StringComparison.Ordinal) && package.EndsWith("-fpm", StringComparison.Ordinal);
            if (risky)
            {
                found.Add(package);
            }
        }

        return found.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
    }

    private static string Join(IReadOnlyList<string> values, int max = 8) =>
        string.Join(", ", values.Take(max)) + (values.Count > max ? $" and {values.Count - max} more" : "");

    /// <summary>Größe für einen englischen Befund: Dezimaltrenner immer ein Punkt, egal welche Sprache der Host hat.</summary>
    private static string Size(long bytes) => PostUpgradeReport.Size(bytes);
}
