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
}
