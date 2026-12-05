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

    /// <summary>Das nächste Release ist eine Vorabversion (Debian testing, Ubuntu-Entwicklungsversion), kein stabiles Release.</summary>
    public const string Prerelease = "prerelease";

    /// <summary>
    /// Windows: Das Feature-Update ist nicht im Angebot, weil eine Richtlinie das Release festhält oder OS-Upgrades
    /// verbietet – oder weil die Updates von einem WSUS kommen, der es erst freigeben muss.
    /// </summary>
    public const string FeatureUpdateBlocked = "featureUpdateBlocked";

    /// <summary>Windows Server: Ein Release-Wechsel geht nur mit Installationsmedium (setup.exe), nicht über Windows Update.</summary>
    public const string MediaRequired = "mediaRequired";
}

/// <summary>
/// Release-Kanal des Distro-Upgrade-Checks (Einstellungen → Allgemein): Welche Releases zählen als "nächstes Release"?
/// </summary>
public static class ReleaseChannels
{
    /// <summary>Nur erschienene, stabile Releases (Standard).</summary>
    public const string Stable = "stable";

    /// <summary>Auch Vorabversionen: Debian testing und die Ubuntu-Entwicklungsversion (do-release-upgrade -d). Zum Testen.</summary>
    public const string Prerelease = "prerelease";

    public static readonly IReadOnlyList<string> All = [Stable, Prerelease];

    /// <summary>Unbekannt oder leer = <see cref="Stable"/>.</summary>
    public static string Normalize(string? channel) => channel == Prerelease ? Prerelease : Stable;
}

/// <summary>Auftrag release.check: welcher Kanal gilt. Ohne Angabe (älterer Server) nur stabile Releases.</summary>
public sealed record ReleaseCheckRequest(string? Channel = null);

/// <summary>
/// Auftrag release.upgrade: das Distributions-Upgrade ausführen. Der Server schickt mit, was er erwartet; der Host
/// prüft vorher selbst noch einmal und bricht ab, wenn sich etwas geändert hat (anderes Ziel, neue Blocker).
/// </summary>
/// <param name="TargetName">Erwartetes Ziel-Release, wie der Host es beim letzten Check genannt hat.</param>
/// <param name="Method">Erwarteter Weg: <see cref="ReleaseReadinessReport.Methods.DoReleaseUpgrade"/> oder <see cref="ReleaseReadinessReport.Methods.Apt"/>.</param>
/// <param name="Channel">Release-Kanal, damit der Host dasselbe Ziel ermittelt wie der Server.</param>
public sealed record ReleaseUpgradeRequest(string? TargetName, string Method, string? Channel = null);

/// <summary>
/// Eine Paketquelle im Probelauf: Welche Suite hätte sie nach dem Upgrade, und bietet die Adresse das neue Release
/// überhaupt an? Aufgeführt werden die Quellen, die der Upgrade selbst umstellt (<see cref="Own"/>) und die
/// Fremdquellen, die auf dem alten Release stehen bleiben und ihn damit verhindern.
/// </summary>
/// <param name="Source">"URI Suite", wie sie jetzt in der Datei steht.</param>
/// <param name="File">Datei unter /etc/apt, in der sie steht.</param>
/// <param name="TargetSuite">Suite, die sie nach dem Upgrade tragen müsste, z. B. "trixie-security".</param>
/// <param name="Available">
/// Antwortet die Adresse für <paramref name="TargetSuite"/> mit einer Release-Datei? null = nicht geprüft (keine
/// HTTP-Adresse, Zeitüberschreitung).
/// </param>
/// <param name="Own">Quelle der Distribution: die stellt der Upgrade selbst um. Sonst: Handarbeit vorher.</param>
public sealed record ReleasePreviewSource(string Source, string? File, string TargetSuite, bool? Available, bool Own);

/// <summary>
/// Ergebnis von release.preview: der Probelauf des Release-Upgrades (nur Debian). Er rechnet mit umgeschriebenen
/// Quellen in einem eigenen Verzeichnis durch, was das Upgrade täte, und lässt den Host dabei unberührt – keine
/// Quelle wird geändert, kein Paket installiert, nichts neu gestartet. Danach ist das Verzeichnis wieder weg.
/// </summary>
/// <param name="Ran">Der Probelauf ist durchgelaufen; sonst sagt <paramref name="Problem"/>, warum nicht.</param>
/// <param name="Problem">Warum es keine Zahlen gibt (Ubuntu, kein Ziel, apt-get update gescheitert).</param>
/// <param name="Upgraded">Pakete, die eine neue Version bekämen.</param>
/// <param name="Installed">Pakete, die neu dazukämen.</param>
/// <param name="Removed">Pakete, die entfallen würden (siehe <paramref name="RemovedPackages"/>).</param>
/// <param name="KeptBack">Pakete, die apt zurückhalten würde: meist ein Zeichen für eine Quelle, die noch fehlt.</param>
/// <param name="DownloadBytes">Was heruntergeladen würde; 0 = unbekannt.</param>
/// <param name="DiskBytes">Was danach zusätzlich belegt wäre (negativ = es würde Platz frei); 0 = unbekannt.</param>
/// <param name="Problems">Meldungen, die jemand lesen sollte: unerreichbare Quelle, Warnung von apt.</param>
public sealed record ReleasePreviewReport(
    string? Codename,
    string? TargetName,
    string Method,
    bool Ran,
    string? Problem,
    int Upgraded,
    int Installed,
    int Removed,
    int KeptBack,
    long DownloadBytes,
    long DiskBytes,
    IReadOnlyList<string> RemovedPackages,
    IReadOnlyList<ReleasePreviewSource> Sources,
    IReadOnlyList<string> Problems,
    DateTime CheckedAtUtc)
{
    /// <summary>Fremdquellen, die auf dem alten Release stehen bleiben: sie halten den Upgrade auf.</summary>
    public IEnumerable<ReleasePreviewSource> Blocking => Sources.Where(s => !s.Own);

    /// <summary>Davon die, deren Adresse das neue Release schon anbietet: ein Umstellen genügt.</summary>
    public int BlockingReady => Blocking.Count(s => s.Available == true);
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
/// <param name="TargetIsPrerelease">Das Ziel ist eine Vorabversion (nur im Kanal <see cref="ReleaseChannels.Prerelease"/>).</param>
public sealed record ReleaseReadinessReport(
    string? DistroId,
    string? Codename,
    string? VersionId,
    string? TargetName,
    string Method,
    bool UpgradeAvailable,
    IReadOnlyList<ReadinessFinding> Findings,
    DateTime CheckedAtUtc,
    bool TargetIsPrerelease = false)
{
    public int Blockers => Findings.Count(f => f.Severity == ReadinessSeverity.Blocker);

    public int Warnings => Findings.Count(f => f.Severity == ReadinessSeverity.Warning);

    /// <summary>
    /// Bericht auf den eingestellten Kanal zuschneiden. Im Kanal "stable" zählt eine Vorabversion nicht als nächstes
    /// Release: Ziel und Hinweis fallen weg. Das fängt auch Agents ab, die den Kanal noch nicht kennen (sie nannten nach
    /// trixie schon forky, das noch Debian testing ist), und Berichte, die vor einem Wechsel des Kanals gespeichert wurden.
    /// </summary>
    public ReleaseReadinessReport ForChannel(string? channel)
    {
        var prerelease = TargetName is not null
                         && (TargetIsPrerelease || Method == Methods.Apt && DistroReleases.IsDebianPrerelease(TargetName));
        if (!prerelease)
        {
            return this;
        }

        return ReleaseChannels.Normalize(channel) == ReleaseChannels.Prerelease
            ? this with { TargetIsPrerelease = true }
            : this with
            {
                TargetName = null,
                UpgradeAvailable = false,
                TargetIsPrerelease = false,
                Findings = Findings.Where(f => f.Code != ReadinessCodes.Prerelease).ToList(),
            };
    }

    /// <summary>Methoden (siehe <see cref="Method"/>).</summary>
    public static class Methods
    {
        public const string DoReleaseUpgrade = "do-release-upgrade";
        public const string Apt = "apt";
        public const string Proxmox = "proxmox";

        /// <summary>
        /// Windows: Das Feature-Update steht bei Windows Update bereit. AIOPatcher zeigt es nur an – ausgeführt wird
        /// es dort, denn ein Feature-Update startet den Host während des Vorgangs mehrmals selbst neu.
        /// </summary>
        public const string Windows = "windows";

        public const string None = "none";
    }
}

/// <summary>
/// Release-Folge der unterstützten Distributionen. Debian hat kein Werkzeug, das das nächste Release nennt (anders als
/// Ubuntu mit "do-release-upgrade -c"), deshalb hier als Liste.
/// </summary>
public static class DistroReleases
{
    /// <summary>
    /// Debian-Releases in ihrer Reihenfolge: Die Liste steht bei den Support-Daten (<see cref="DistroSupport.Debian"/>),
    /// damit es nur eine Stelle gibt, an der ein neues Release eingetragen wird.
    /// </summary>
    public static IReadOnlyList<DistroRelease> Debian => DistroSupport.Debian;

    /// <summary>Ist das ein bekannter Debian-Codename, der noch nicht erschienen ist (testing)?</summary>
    public static bool IsDebianPrerelease(string? codename) =>
        Debian.Any(d => !d.Released && string.Equals(d.Codename, codename?.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Nächster Debian-Codename nach diesem; null beim neuesten bekannten oder bei unbekanntem Namen. Ein noch nicht
    /// erschienenes Release (testing) nur mit <paramref name="includePrerelease"/>.
    /// </summary>
    public static string? NextDebian(string? codename, bool includePrerelease = false)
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

        if (index < 0 || index + 1 >= Debian.Count)
        {
            return null;
        }

        var next = Debian[index + 1];
        return next.Released || includePrerelease ? next.Codename : null;
    }

    /// <summary>Alle bekannten Codenames (Debian), für den Suiten-Vergleich bei Fremdquellen.</summary>
    public static IEnumerable<string> AllDebianCodenames => Debian.Select(d => d.Codename);
}
