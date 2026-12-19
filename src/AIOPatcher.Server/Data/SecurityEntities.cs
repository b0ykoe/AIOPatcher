namespace AIOPatcher.Server.Data;

/// <summary>Bewertung einer CVE: EPSS (Wahrscheinlichkeit einer Ausnutzung) und Eintrag im CISA-KEV-Katalog.</summary>
public sealed class CveInfo
{
    /// <summary>z. B. "CVE-2024-3094".</summary>
    public required string Id { get; set; }

    /// <summary>0..1, Wahrscheinlichkeit einer Ausnutzung in den nächsten 30 Tagen (FIRST EPSS).</summary>
    public double? Epss { get; set; }
    public double? EpssPercentile { get; set; }

    /// <summary>CVSS-Basiswert 0..10 der CVE (NVD-Spiegel, null = unbekannt oder Spiegel noch nicht da).</summary>
    public double? Cvss { get; set; }

    /// <summary>Wird laut CISA aktiv ausgenutzt.</summary>
    public bool IsKev { get; set; }
    public DateTime? KevDateAdded { get; set; }
    public string? KevName { get; set; }
    public bool KevRansomware { get; set; }

    /// <summary>Was CISA verlangt ("requiredAction", englisch), z. B. Gegenmaßnahmen des Herstellers oder abschalten.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(1000)]
    public string? KevAction { get; set; }

    /// <summary>Frist, die CISA US-Behörden setzt: ein Anhaltspunkt, wie dringend es ist.</summary>
    public DateTime? KevDueDate { get; set; }

    /// <summary>Hinweise von CISA, vor allem Links zu Hersteller und Richtlinien.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(2000)]
    public string? KevNotes { get; set; }

    public DateTime? EpssUpdatedAt { get; set; }
}

/// <summary>Zwischenspeicher für Abfragen bei OSV.dev und MSRC (Schlüssel z. B. "osv|Debian:12|openssl|3.0.13-1|3.0.15-1").</summary>
public sealed class VulnLookup
{
    public required string Key { get; set; }

    /// <summary>Kommagetrennte CVE-IDs, leer = keine bekannt.</summary>
    public string Cves { get; set; } = "";
    public DateTime FetchedAt { get; set; }
}

/// <summary>
/// Einstufung einer CVE durch das Debian-Sicherheitsteam je Quellpaket (Security Tracker). Gespeichert wird nur,
/// was in allen Releases als "unimportant" gilt: Dafuer kommt kein Update, die Zeile ist in jeder Liste Rauschen.
/// Eintraege im KEV-Katalog werden trotzdem nie versteckt.
/// </summary>
public sealed class DebianCveUrgency
{
    [System.ComponentModel.DataAnnotations.MaxLength(100)]
    public required string Source { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(30)]
    public required string CveId { get; set; }

    /// <summary>Bisher immer "unimportant"; als Text, damit spaetere Stufen ohne Migration dazukommen koennen.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(30)]
    public required string Urgency { get; set; }
}

/// <summary>Docker-Container auf einem Host, wie zuletzt vom Agent gemeldet.</summary>
public sealed class ContainerInfo
{
    public long Id { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }

    public required string Name { get; set; }

    /// <summary>Konfiguriertes Image, z. B. "nginx:1.27" oder "ghcr.io/org/app:latest".</summary>
    public required string Image { get; set; }

    /// <summary>Normalisierte Referenz für den Registry-Abgleich ("docker.io/library/nginx:1.27"), null bei Digest-gepinnten Images.</summary>
    public string? Reference { get; set; }
    public string? ImageId { get; set; }

    /// <summary>
    /// Digests des lokalen Images aus RepoDigests für dieses Repository ("sha256:…", mehrere durch Leerzeichen getrennt:
    /// ein Image kann über mehrere Tags gezogen worden sein). null bei lokal gebauten Images.
    /// </summary>
    public string? LocalDigest { get; set; }

    /// <summary>Gilt das lokale Image als aktuell, wenn die Registry diesen Digest meldet?</summary>
    public bool HasDigest(string remote) => LocalDigest is not null && LocalDigest.Split(' ').Contains(remote);
    public string? State { get; set; }
    public DateTime SeenAt { get; set; }

    /// <summary>Volle Container-ID (für die Paketliste per docker cp); ältere Agents melden keine.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(100)]
    public string? ContainerId { get; set; }

    public int? ExitCode { get; set; }
    public DateTime? StartedAt { get; set; }

    /// <summary>
    /// Letztes Ende. Legt ein Update einen gestoppten Container neu an, kennt Docker seinen letzten Lauf nicht mehr; dann steht
    /// hier der des Vorgängers (<see cref="Services.Security.ContainerUpdateService.KeepLastRun"/>).
    /// </summary>
    public DateTime? FinishedAt { get; set; }

    /// <summary>Healthcheck: "healthy", "unhealthy", "starting"; null ohne Healthcheck.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(20)]
    public string? Health { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(30)]
    public string? RestartPolicy { get; set; }

    /// <summary>Image stammt aus keiner Registry (selbst gebaut, keine RepoDigests): nicht gegen eine Registry prüfbar.</summary>
    public bool LocalImage { get; set; }

    /// <summary>
    /// Selbst gebaut per Compose: Basis-Image der letzten Dockerfile-Stufe, z. B. "debian:12". Dann zeigen
    /// <see cref="Reference"/> und <see cref="LocalDigest"/> auf dieses Basis-Image (Update = neu bauen).
    /// </summary>
    [System.ComponentModel.DataAnnotations.MaxLength(300)]
    public string? BaseImage { get; set; }

    /// <summary>Compose-Projekt und -Dienst (null = nicht per Compose gestartet).</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? ComposeProject { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? ComposeService { get; set; }

    /// <summary>Compose-Dateien laut Label, durch Komma getrennt.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(1000)]
    public string? ComposeFiles { get; set; }

    /// <summary>Liegen alle Compose-Dateien auf dem Host? (Portainer-Stacks: nein)</summary>
    public bool ComposeFilesFound { get; set; }

    /// <summary>Übrig geblieben: Die Compose-Dateien sind da, der Dienst steht aber nicht mehr darin. false auch, wenn der Agent es nicht prüfen konnte.</summary>
    public bool ComposeServiceMissing { get; set; }

    /// <summary>Update-Rezept des Compose-Projekts (z. B. "mailcow"): hat Vorrang vor pull/up. null = keins.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(40)]
    public string? UpdateRecipe { get; set; }

    /// <summary>Lokale Policy des Hosts erlaubt das Rezept (allowUpdateRecipes und Container-Updates).</summary>
    public bool UpdateRecipeAllowed { get; set; }

    /// <summary>Installierte Version der App mit Update-Rezept, z. B. "2026-09"; null = unbekannt.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string? UpdateRecipeVersion { get; set; }

    /// <summary>Neuere Version der App; null = aktuell oder nicht geprüft.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string? UpdateRecipeAvailable { get; set; }

    /// <summary>Warum sich zuletzt nicht feststellen ließ, ob es eine neue Version gibt. Die beiden Versionen sind dann die von davor.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(300)]
    public string? UpdateRecipeError { get; set; }

    /// <summary>Letzte Prüfung auf eine neue Version; null = der Agent prüft (noch) nicht.</summary>
    public DateTime? UpdateRecipeCheckedAt { get; set; }

    /// <summary>Nur ohne Compose: ob der Agent ihn neu anlegen kann (<see cref="Contracts.RecreateState"/>); null = Compose oder älterer Agent.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string? Recreate { get; set; }

    /// <summary>
    /// Warum sich der Container nicht per Klick aktualisieren lässt: "portainer", "noFile", "noService", ohne Compose "agent" (zu alt)
    /// oder ein Grund aus <see cref="Contracts.RecreateState"/>; null = geht. Was als Update zählt: <see cref="Services.ContainerRules"/>.
    /// </summary>
    public string? UpdateBlocker =>
        ComposeProject is null || ComposeService is null ? Recreate is null ? "agent" : Recreate == Contracts.RecreateState.Ok ? null : Recreate
        : ComposeFilesFound ? ComposeServiceMissing ? "noService" : null
        : (ComposeFiles ?? "").Split(',').Any(f => f.StartsWith("/data/compose/", StringComparison.Ordinal)) ? "portainer"
        : "noFile";
}

/// <summary>
/// Lücke in einem installierten Paket, für die es (noch) kein Update gibt. Nur relevante werden gespeichert
/// (KEV oder EPSS über der Schwelle), sonst würde allein der Linux-Kernel tausende Einträge erzeugen.
/// </summary>
public sealed class HostVulnerability
{
    public long Id { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }
    public required string CveId { get; set; }

    /// <summary>Quellpaket, z. B. "openssl".</summary>
    public required string Package { get; set; }

    /// <summary>Version des Quellpakets.</summary>
    public string? InstalledVersion { get; set; }
    public DateTime FoundAt { get; set; }

    /// <summary>
    /// Version, in der die Distribution die Lücke behoben hat, die dieser Host aber noch nicht als Update meldet; null = noch kein Fix.
    /// Meist kommt das Update mit dem nächsten Scan, sonst fehlt eine Paketquelle.
    /// </summary>
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? FixedIn { get; set; }

    /// <summary>Debian hat diese Version selbst gebaut. Nur dann gilt dessen Einstufung (<see cref="DebianCveUrgency"/>).</summary>
    public bool DebianBuild { get; set; }
}

/// <summary>
/// Lücke ohne Fix, auf die jemand wartet (siehe <see cref="AIOPatcher.Server.Services.Security.FixWatch"/>): Erscheint ein Update,
/// geht eine Nachricht raus, und der Eintrag verschwindet.
/// </summary>
public sealed class VulnerabilityWatch
{
    public long Id { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(40)]
    public required string CveId { get; set; }

    /// <summary>Container, in dessen Image sie steckt; leer = Paket des Hosts.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string Container { get; set; } = "";

    /// <summary>Seit wann sie ohne Fix offen ist (soweit AIOPatcher es weiß).</summary>
    public DateTime Since { get; set; }

    /// <summary>Seit wann die Distribution einen Fix veröffentlicht hat, den der Host noch nicht als Update meldet.</summary>
    public DateTime? PublishedAt { get; set; }

    /// <summary>Dass sie hier offen ist, wurde schon gemeldet (nur KEV und nur, solange sie niemand akzeptiert hat).</summary>
    public bool Reported { get; set; }

    /// <summary>Dass der veröffentlichte Fix nicht ankommt, wurde schon gemeldet.</summary>
    public bool StuckNotified { get; set; }
}

/// <summary>
/// Bewusst hingenommene Lücke: wird auf der Sicherheitsseite ausgeblendet. HostId null = auf allen Hosts (auch künftigen).
/// ExpiresAt: danach wieder sichtbar (z. B. "in 30 Tagen nachsehen, ob es einen Fix gibt"). UntilFix: sichtbar, sobald es einen gibt.
/// </summary>
public sealed class VulnerabilityAck
{
    public long Id { get; set; }
    public required string CveId { get; set; }
    public Guid? HostId { get; set; }
    public ManagedHost? Host { get; set; }
    public string? Note { get; set; }
    public required string CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Gilt nur, solange nichts hilft: Mit einem Update, einem neueren Image oder einem veröffentlichten Fix ist die Lücke wieder offen.</summary>
    public bool UntilFix { get; set; }

    /// <param name="fixAvailable">Gibt es dort inzwischen ein Update, ein neueres Image oder einen veröffentlichten Fix?</param>
    public bool Covers(Guid hostId, DateTime now, bool fixAvailable) =>
        (HostId is null || HostId == hostId) && (ExpiresAt is null || ExpiresAt > now) && !(UntilFix && fixAvailable);
}

/// <summary>Installiertes Programm bzw. Paket eines Hosts (vom Agent, ersetzt bei jedem Inventar-Scan).</summary>
public sealed class InstalledApp
{
    public long Id { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }

    public required string Name { get; set; }
    public string? Version { get; set; }
    public string? Publisher { get; set; }

    /// <summary>"dpkg", "snap", "registry", "winget".</summary>
    public required string Source { get; set; }

    /// <summary>Debian-Quellpaket bzw. winget-ID.</summary>
    public string? PackageId { get; set; }
    public string? AvailableVersion { get; set; }

    /// <summary>Version des Debian-Quellpakets (null bei älteren Agents und anderen Quellen).</summary>
    public string? SourceVersion { get; set; }

    /// <summary>Herstellerseite laut Windows-Registry.</summary>
    public string? Url { get; set; }
}

/// <summary>Letzter bekannter Digest eines Image-Tags in der Registry (gecacht, gilt für alle Hosts).</summary>
public sealed class ImageCheck
{
    /// <summary>Normalisierte Referenz, z. B. "docker.io/library/nginx:1.27".</summary>
    public required string Reference { get; set; }
    public string? RemoteDigest { get; set; }

    /// <summary>Seit wann die Registry diesen Digest meldet (für die Wartezeit von Patch-Plänen).</summary>
    public DateTime? RemoteDigestSince { get; set; }
    public DateTime CheckedAt { get; set; }
    public string? Error { get; set; }

    /// <summary>Für diesen Remote-Digest wurde schon benachrichtigt.</summary>
    public string? NotifiedDigest { get; set; }
}

/// <summary>
/// Paketliste eines Images (je Image-ID einmal, für alle Hosts), gelesen aus einem seiner Container. Der CVE-Abgleich
/// läuft wie bei Hosts über OSV (<see cref="Ecosystem"/>).
/// </summary>
public sealed class ImagePackageSet
{
    [System.ComponentModel.DataAnnotations.MaxLength(100)]
    public required string ImageId { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(40)]
    public string? OsId { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(40)]
    public string? OsVersion { get; set; }

    /// <summary>"dpkg" oder "apk"; null ohne Paketdatenbank.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(10)]
    public string? Format { get; set; }

    /// <summary>OSV-Ökosystem, z. B. "Debian:12", "Alpine:v3.20"; null = nicht prüfbar.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(60)]
    public string? Ecosystem { get; set; }

    /// <summary>Pakete als JSON (Name, Version, Quelle, Quellversion).</summary>
    public string Packages { get; set; } = "[]";

    public int PackageCount { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(300)]
    public string? Error { get; set; }

    public DateTime CollectedAt { get; set; }

    /// <summary>Letzter Abgleich mit OSV; null = noch nie.</summary>
    public DateTime? ScannedAt { get; set; }

    /// <summary>KEV-CVEs, die für dieses Image schon gemeldet wurden.</summary>
    public string? NotifiedKevCves { get; set; }
}

/// <summary>Relevante Lücke (KEV oder EPSS ab 5 %) in einem Paket eines Images.</summary>
public sealed class ImageVulnerability
{
    public long Id { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(100)]
    public required string ImageId { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(30)]
    public required string CveId { get; set; }

    /// <summary>Quellpaket, z. B. "openssl".</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public required string Package { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(200)]
    public string? InstalledVersion { get; set; }

    public DateTime FoundAt { get; set; }

    /// <inheritdoc cref="HostVulnerability.DebianBuild"/>
    public bool DebianBuild { get; set; }
}

/// <summary>
/// Vor dem Löschen geschützt (siehe <see cref="AIOPatcher.Server.Services.ContainerProtections"/>): ganzer Server, ein Stack oder ein
/// einzelner Container. Nur Namen, kein Bezug auf <see cref="ContainerInfo"/>: Die Liste des Agents wird bei jeder Meldung ersetzt.
/// </summary>
public sealed class ContainerProtection
{
    public long Id { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }

    /// <summary>"host", "stack" oder "container".</summary>
    public required string Scope { get; set; }

    /// <summary>Compose-Projekt bzw. Container; leer beim ganzen Server.</summary>
    public required string Name { get; set; }
    public required string CreatedBy { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>
/// Vorrat für den Compose-Editor (Mini-Docker-Manager): Inhalt einer Compose-Datei, verschlüsselt per Data Protection (kann
/// Passwörter enthalten). Der Agent meldet je Datei einen Hash; den Inhalt holt der Server nur bei neuem Hash. Gelöscht, wenn
/// der Host es nicht mehr erlaubt, der Funktionsschalter aus ist oder der Host entfernt wird.
/// </summary>
public sealed class ComposeCacheEntry
{
    public long Id { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }
    public required string Project { get; set; }
    public required string Path { get; set; }

    /// <summary>Hash, den der Agent zuletzt gemeldet hat (Stand auf dem Host).</summary>
    public required string ReportedSha256 { get; set; }
    public DateTime ReportedAt { get; set; }

    /// <summary>Hash des gespeicherten Inhalts; null = noch nicht geholt.</summary>
    public string? Sha256 { get; set; }
    public string? ProtectedContent { get; set; }
    public DateTime? CachedAt { get; set; }
}
