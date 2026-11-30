namespace AIOPatcher.Contracts;

// Distro-Upgrade (Debian/Ubuntu auf das nächste Release): Stufe 1 ist der reine Bereitschafts-Check. Er ändert nichts,
// er sammelt nur Befunde. Der Upgrade selbst bleibt Handarbeit, bis es einen eigenen Auftragstyp dafür gibt.

/// <summary>Gewicht eines Befunds.</summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ReadinessSeverity>))]
public enum ReadinessSeverity
{
    /// <summary>So nicht: das Upgrade würde scheitern oder den Host unerreichbar machen.</summary>
    Blocker,

    /// <summary>Geht, aber jemand muss hinterher nacharbeiten oder vorher entscheiden.</summary>
    Warning,

    /// <summary>Nur zur Kenntnis.</summary>
    Info,
}

/// <summary>
/// Kennungen der Befunde. Die Oberfläche übersetzt darüber den Titel (i18n "release.finding_&lt;code&gt;"), der
/// <see cref="ReadinessFinding.Detail"/> des Agents steht darunter (Werte, Pfade, Paketnamen).
/// </summary>
public static class ReadinessCodes
{
    /// <summary>Zurückgehaltene Pakete (apt-mark showhold): beim Release-Wechsel blockieren sie die Abhängigkeiten.</summary>
    public const string HeldPackages = "heldPackages";

    /// <summary>Halb konfigurierte oder kaputte Pakete (dpkg --audit).</summary>
    public const string BrokenPackages = "brokenPackages";

    /// <summary>Das aktuelle Release ist noch nicht voll gepatcht.</summary>
    public const string PendingUpdates = "pendingUpdates";

    /// <summary>Neustart steht aus: erst mit dem laufenden neuen Kernel upgraden.</summary>
    public const string RebootPending = "rebootPending";

    /// <summary>Zu wenig Platz im Wurzeldateisystem.</summary>
    public const string DiskRoot = "diskRoot";

    /// <summary>Zu wenig Platz in /boot (neue Kernel brauchen Platz).</summary>
    public const string DiskBoot = "diskBoot";

    /// <summary>Fremd-Paketquellen zeigen auf das alte Release und müssen umgestellt werden.</summary>
    public const string ThirdPartySources = "thirdPartySources";

    /// <summary>Nicht ladbare Paketquellen (schon aus dem Update-Scan bekannt).</summary>
    public const string BrokenSources = "brokenSources";

    /// <summary>GRUB ist auf kein vorhandenes Gerät eingerichtet: nach dem Upgrade bootet der Host nicht.</summary>
    public const string GrubDevice = "grubDevice";

    /// <summary>Dienste mit eigenem Major-Wechsel (PostgreSQL, MariaDB/MySQL, PHP-FPM): Datenmigration von Hand.</summary>
    public const string RiskyServices = "riskyServices";

    /// <summary>Ubuntu ohne do-release-upgrade (Paket ubuntu-release-upgrader-core fehlt).</summary>
    public const string UpgraderMissing = "upgraderMissing";

    /// <summary>Proxmox VE/PBS: eigener Upgrade-Pfad mit dem Prüfskript der Distribution.</summary>
    public const string Proxmox = "proxmox";

    /// <summary>Container (LXC/Docker): kein eigener Kernel, der Upgrade-Pfad hängt am Wirt.</summary>
    public const string Container = "container";

    /// <summary>Für diese Distribution kennt AIOPatcher keinen Upgrade-Pfad.</summary>
    public const string UnknownDistro = "unknownDistro";

    /// <summary>Ein Befund konnte nicht erhoben werden (Befehl fehlt, keine Rechte).</summary>
    public const string CheckFailed = "checkFailed";
}

/// <param name="Code">Siehe <see cref="ReadinessCodes"/>.</param>
/// <param name="Detail">Konkrete Werte in Englisch (Paketnamen, Pfade, Größen); null, wenn der Titel alles sagt.</param>
public sealed record ReadinessFinding(string Code, ReadinessSeverity Severity, string? Detail = null);

/// <summary>
/// Ergebnis von release.check: Wo steht der Host, welches Release käme als nächstes, und was spricht dagegen.
/// Alles nur gelesen – der Check fasst den Host nicht an.
/// </summary>
/// <param name="DistroId">/etc/os-release ID, z. B. "debian", "ubuntu".</param>
/// <param name="Codename">/etc/os-release VERSION_CODENAME, z. B. "bookworm", "jammy".</param>
/// <param name="VersionId">/etc/os-release VERSION_ID, z. B. "12", "22.04".</param>
/// <param name="TargetName">Nächstes Release, wie es der Host nennt (Debian: Codename, Ubuntu: Version laut do-release-upgrade).</param>
/// <param name="Method">Weg dorthin: "do-release-upgrade" (Ubuntu), "apt" (Debian), "proxmox", "none" (keiner bekannt).</param>
/// <param name="UpgradeAvailable">Es gibt ein nächstes Release für diesen Host.</param>
public sealed record ReleaseReadinessReport(
    string? DistroId,
    string? Codename,
    string? VersionId,
    string? TargetName,
    string Method,
    bool UpgradeAvailable,
    IReadOnlyList<ReadinessFinding> Findings,
    DateTime CheckedAtUtc)
{
    public int Blockers => Findings.Count(f => f.Severity == ReadinessSeverity.Blocker);

    public int Warnings => Findings.Count(f => f.Severity == ReadinessSeverity.Warning);

    /// <summary>Methoden (siehe <see cref="Method"/>).</summary>
    public static class Methods
    {
        public const string DoReleaseUpgrade = "do-release-upgrade";
        public const string Apt = "apt";
        public const string Proxmox = "proxmox";
        public const string None = "none";
    }
}

/// <summary>
/// Release-Folge der unterstützten Distributionen. Debian hat kein Werkzeug, das das nächste Release nennt (anders als
/// Ubuntu mit "do-release-upgrade -c"), deshalb hier als Liste. Beim Erscheinen eines neuen Debian-Release ergänzen.
/// </summary>
public static class DistroReleases
{
    /// <summary>Debian: Codename und VERSION_ID in Reihenfolge.</summary>
    public static readonly IReadOnlyList<(string Codename, string Version)> Debian =
    [
        ("buster", "10"),
        ("bullseye", "11"),
        ("bookworm", "12"),
        ("trixie", "13"),
        ("forky", "14"),
    ];

    /// <summary>Nächster Debian-Codename nach diesem; null beim neuesten bekannten oder bei unbekanntem Namen.</summary>
    public static string? NextDebian(string? codename)
    {
        if (string.IsNullOrWhiteSpace(codename))
        {
            return null;
        }

        var index = -1;
        for (var i = 0; i < Debian.Count; i++)
        {
            if (string.Equals(Debian[i].Codename, codename.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                index = i;
                break;
            }
        }

        return index >= 0 && index + 1 < Debian.Count ? Debian[index + 1].Codename : null;
    }

    /// <summary>Alle bekannten Codenames (Debian), für den Suiten-Vergleich bei Fremdquellen.</summary>
    public static IEnumerable<string> AllDebianCodenames => Debian.Select(d => d.Codename);
}
