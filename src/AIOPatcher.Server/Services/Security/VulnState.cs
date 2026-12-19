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

    public static VulnState Of(bool fixAvailable, bool rated) => fixAvailable ? VulnState.Fixable : rated ? VulnState.NotRelevant : VulnState.NoFix;
}
