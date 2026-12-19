using AIOPatcher.Server.Data;

namespace AIOPatcher.Server.Services.Security;

/// <summary>
/// Was sich gegen eine Lücke auf einem Host oder in einem Container gerade tun lässt. Eingeteilt wird nur hier; die Ansichten
/// zeigen es an und leiten es nicht selbst her.
/// </summary>
public enum VulnState
{
    /// <summary>
    /// Es gibt etwas, das hilft: ein Update (auch ein zurückgehaltenes), ein neueres Image (auch eines, das sich nicht von hier
    /// einspielen lässt) oder einen veröffentlichten Fix, den der Host noch nicht als Update meldet. Nur das ist rot.
    /// </summary>
    Fixable,

    /// <summary>Betroffen, und noch gibt es keinen Fix. Konform ist der Host bei einer KEV-Lücke erst, wenn sie jemand akzeptiert hat.</summary>
    NoFix,

    /// <summary>Die Distribution führt das Paket als betroffen, hält die Lücke bei sich aber für unwichtig; ein Update kommt dafür nicht. Zählt nicht, wird aber genannt.</summary>
    NotRelevant,
}

public static class VulnStates
{
    /// <summary>
    /// Gilt Debians „unimportant“ für dieses Paket? Nur, wenn Debian es selbst gebaut hat: Dasselbe Quellpaket aus Alpine oder von
    /// NodeSource kann sehr wohl betroffen sein (CVE-2026-123158 trifft genau Alpine, Debian nicht).
    /// </summary>
    public static bool IsRated(HostVulnerability v, HashSet<(string Source, string Cve)> unimportant) => v.DebianBuild && unimportant.Contains((v.Package, v.CveId));

    /// <inheritdoc cref="IsRated(HostVulnerability, HashSet{ValueTuple{string, string}})"/>
    public static bool IsRated(ImageVulnerability v, HashSet<(string Source, string Cve)> unimportant) => v.DebianBuild && unimportant.Contains((v.Package, v.CveId));

    /// <summary>
    /// Ebenso für eine Lücke, die ein ausstehendes Update schließt. Wer gebaut hat, sagt hier die apt-Herkunft: Ubuntu übernimmt
    /// Debians Quellpakete, baut sie aber selbst und stuft selbst ein. Andere Quellen bekommen gar keine CVEs zugeordnet.
    /// </summary>
    public static bool IsRated(PendingUpdate u, string cve, HashSet<(string Source, string Cve)> unimportant) =>
        u.SourcePackage is not null && unimportant.Contains((u.SourcePackage, cve))
        && CveMapping.OsvEcosystem(u.Classification)?.StartsWith("Debian:", StringComparison.Ordinal) == true;

    public static VulnState Of(bool fixAvailable, bool rated) => fixAvailable ? VulnState.Fixable : rated ? VulnState.NotRelevant : VulnState.NoFix;
}
