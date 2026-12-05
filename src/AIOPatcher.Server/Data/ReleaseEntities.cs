namespace AIOPatcher.Server.Data;

/// <summary>
/// Letzter Bereitschafts-Check für das nächste Distro-Release (vom Agent gemeldet, release.check).
/// Json: vollständiger <see cref="AIOPatcher.Contracts.ReleaseReadinessReport"/>; die übrigen Felder sind die
/// Zusammenfassung für Listen, damit das JSON dort nicht geladen werden muss.
/// </summary>
public sealed class HostReleaseReadiness
{
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }

    public DateTime CheckedAt { get; set; }
    public required string Json { get; set; }

    /// <summary>Laufendes Release (VERSION_CODENAME), z. B. "bookworm".</summary>
    public string? Codename { get; set; }

    /// <summary>Nächstes Release, wie der Host es nennt; null = keines verfügbar.</summary>
    public string? TargetName { get; set; }

    /// <summary>Siehe <see cref="AIOPatcher.Contracts.ReleaseReadinessReport.Methods"/>.</summary>
    public string Method { get; set; } = AIOPatcher.Contracts.ReleaseReadinessReport.Methods.None;

    public bool UpgradeAvailable { get; set; }
    public int Blockers { get; set; }
    public int Warnings { get; set; }

    /// <summary>
    /// Letzter Probelauf (release.preview) als <see cref="AIOPatcher.Contracts.ReleasePreviewReport"/>; null = noch
    /// keiner. Er steht hier und nicht in einer eigenen Tabelle, weil es wie beim Check genau einen Stand je Host
    /// gibt – den letzten.
    /// </summary>
    public string? PreviewJson { get; set; }

    public DateTime? PreviewAt { get; set; }
}

/// <summary>Zustand eines Hosts in der Upgrade-Schlange.</summary>
public enum UpgradeQueueStatus
{
    /// <summary>Wartet: auf seinen Platz in der Reihe, auf den Zeitpunkt oder auf das Ende einer Patchpause.</summary>
    Waiting,

    /// <summary>Snapshot läuft. Erst wenn er fertig ist, entsteht ein Job.</summary>
    Snapshotting,

    /// <summary>Der Upgrade-Job läuft (oder wartet darauf, dass der Agent ihn abholt).</summary>
    Running,

    Succeeded,
    Failed,

    /// <summary>Nicht gestartet, weil nichts zu tun war oder es nicht erlaubt ist (anderes Ziel, Blocker, Freigabe fehlt).</summary>
    Skipped,

    /// <summary>Von Hand abgebrochen oder nach dem Fehler eines anderen Hosts im selben Stapel nicht mehr begonnen.</summary>
    Cancelled,

    /// <summary>Der Zeitraum war vorbei, bevor dieser Host an die Reihe kam.</summary>
    Expired,
}

/// <summary>
/// Ein Host in der Upgrade-Schlange: Der Server arbeitet sie ab, nicht der Browser. Je Eintrag legt er einen
/// Snapshot an, wartet auf ihn, erstellt den Job und wartet dessen Ergebnis ab – und erst dann kommt der nächste
/// Host. Damit ist auch sichergestellt, dass nie zwei Release-Upgrades gleichzeitig laufen.
/// <para>
/// Der Eintrag bleibt nach dem Ende stehen (Historie der letzten Stapel); das Aufräumen entfernt ihn nach 30 Tagen.
/// </para>
/// </summary>
public sealed class ReleaseUpgradeQueueItem
{
    public long Id { get; set; }

    /// <summary>Hosts, die zusammen in die Schlange gestellt wurden. Scheitert einer, bleibt der Rest des Stapels stehen.</summary>
    public Guid BatchId { get; set; }

    /// <summary>null, wenn der Host inzwischen gelöscht wurde.</summary>
    public Guid? HostId { get; set; }
    public ManagedHost? Host { get; set; }

    /// <summary>Name beim Einstellen (bleibt lesbar, auch wenn der Host gelöscht wird).</summary>
    public required string HostName { get; set; }

    /// <summary>Ziel-Release, wie es beim Einstellen im Dialog stand. Weicht es beim Start ab, wird der Host übersprungen.</summary>
    public required string Target { get; set; }

    /// <summary>Weg dorthin (<see cref="AIOPatcher.Contracts.ReleaseReadinessReport.Methods"/>) beim Einstellen.</summary>
    public required string Method { get; set; }

    /// <summary>Release-Kanal, mit dem das Ziel bestimmt wurde.</summary>
    public required string Channel { get; set; }

    public required string RequestedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Reihenfolge innerhalb des Stapels (Hostname), damit die Reihe vorhersagbar ist.</summary>
    public int Order { get; set; }

    /// <summary>Nicht vor diesem Zeitpunkt beginnen; null = sobald die Reihe frei ist.</summary>
    public DateTime? StartAfter { get; set; }

    /// <summary>Nach diesem Zeitpunkt keinen Host mehr beginnen (Ende des Zeitraums); null = ohne Ende.</summary>
    public DateTime? NotAfter { get; set; }

    public UpgradeQueueStatus Status { get; set; } = UpgradeQueueStatus.Waiting;

    /// <summary>Name des Snapshots vor dem Upgrade.</summary>
    public string? Snapshot { get; set; }

    /// <summary>Laufende Aufgabe beim Hypervisor (Proxmox-UPID bzw. Hetzner-Action-ID).</summary>
    public string? PendingTask { get; set; }

    /// <summary>Bis wann der Snapshot fertig sein muss.</summary>
    public DateTime? PrepareDeadline { get; set; }

    public Guid? JobId { get; set; }

    /// <summary>Was zuletzt passiert ist, in der Sprache des Servers.</summary>
    public string? Message { get; set; }

    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    /// <summary>Wartet noch oder ist unterwegs: Solche Einträge arbeitet die Schlange ab.</summary>
    public bool IsOpen => Status is UpgradeQueueStatus.Waiting or UpgradeQueueStatus.Snapshotting or UpgradeQueueStatus.Running;
}
