using System.Text.RegularExpressions;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Windows;

/// <summary>
/// Was der Host über sein Windows-Release sagt – erhoben von <see cref="WindowsRelease"/>. Nur Tatsachen, keine
/// Bewertung; die macht <see cref="WindowsReleaseFacts.Evaluate"/>, damit sie sich ohne Windows und ohne
/// Windows-Update-Dienst prüfen lässt.
/// </summary>
/// <param name="Product">ProductName aus der Registry, z. B. "Windows Server 2022 Standard", "Windows 11 Pro".</param>
/// <param name="Release">DisplayVersion bzw. ReleaseId, z. B. "24H2", "1809"; null = nicht gemeldet.</param>
/// <param name="Build">Build mit Patchstand, z. B. "26100.2314".</param>
/// <param name="Server">Windows Server (InstallationType "Server" bzw. "Server Core").</param>
/// <param name="Offered">Titel des angebotenen Feature-Updates laut Windows Update; null = keines im Angebot.</param>
/// <param name="PinnedTo">Richtlinie TargetReleaseVersionInfo: Das Release ist festgehalten (z. B. "23H2").</param>
/// <param name="UpgradesBlocked">Richtlinie verbietet OS-Upgrades (DisableOSUpgrade).</param>
/// <param name="Wsus">Updates kommen von einem WSUS: Ein Feature-Update muss dort erst freigegeben werden.</param>
/// <param name="FreeGb">Freier Platz auf dem Systemlaufwerk in GB; negativ = nicht gelesen.</param>
/// <param name="Errors">Was nicht erhoben werden konnte (Dienst aus, keine Rechte).</param>
public sealed record WindowsReleaseFacts(
    string Product,
    string? Release,
    string? Build,
    bool Server,
    string? Offered,
    string? PinnedTo,
    bool UpgradesBlocked,
    bool Wsus,
    bool RebootPending,
    double FreeGb,
    IReadOnlyList<string> Errors)
{
    /// <summary>So viel Platz will ein Feature-Update auf dem Systemlaufwerk; darunter bricht setup.exe ab.</summary>
    public const int NeededGb = 25;

    /// <summary>"Windows 11, version 24H2" → "24H2"; die Titel führen die Bezeichnung so.</summary>
    private static readonly Regex ReleaseInTitle = new(@"\b(2[0-9]H[12])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>"Upgrade to Windows 11 (business editions), version 24H2" → "Windows 11".</summary>
    private static readonly Regex ProductInTitle = new(@"\bWindows (?:Server )?(?:\d{4}|1[01])\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// Kurzname des angebotenen Ziels aus dem Titel von Windows Update: Produkt und Release-Bezeichnung, so weit
    /// beides drinsteht ("Windows 11 24H2"). Sonst der Titel selbst, gekürzt – lieber sperrig als falsch.
    /// </summary>
    public static string TargetName(string title)
    {
        var product = ProductInTitle.Match(title);
        var release = ReleaseInTitle.Match(title);
        if (product.Success && release.Success)
        {
            return $"{product.Value} {release.Value.ToUpperInvariant()}";
        }

        if (product.Success)
        {
            return product.Value;
        }

        if (release.Success)
        {
            return release.Value.ToUpperInvariant();
        }

        var trimmed = title.Trim();
        return trimmed.Length <= 60 ? trimmed : trimmed[..60].TrimEnd() + "…";
    }

    /// <summary>
    /// Bewertung für das Dashboard. AIOPatcher führt das Feature-Update nicht aus (siehe
    /// <see cref="ReleaseReadinessReport.Methods.Windows"/>); die Befunde sagen, was dem Weg dorthin im Weg steht.
    /// </summary>
    public ReleaseReadinessReport Evaluate(DateTime nowUtc)
    {
        var findings = new List<ReadinessFinding>();
        var target = Offered is { Length: > 0 } offered ? TargetName(offered) : null;

        void Add(string code, ReadinessSeverity severity, string? detail = null) => findings.Add(new ReadinessFinding(code, severity, detail));

        // Neustart zuerst: Solange einer aussteht, lehnt setup.exe schon den Start ab. Steht gar kein Feature-Update
        // an, ist das hier kein Befund – dass ein Neustart aussteht, sagt der Host ohnehin an anderer Stelle.
        if (RebootPending && target is not null)
        {
            Add(ReadinessCodes.RebootPending, ReadinessSeverity.Blocker);
        }

        if (FreeGb >= 0 && FreeGb < NeededGb)
        {
            Add(ReadinessCodes.DiskRoot, target is null ? ReadinessSeverity.Warning : ReadinessSeverity.Blocker,
                string.Create(System.Globalization.CultureInfo.InvariantCulture,
                    $"{FreeGb:0.#} GB free on the system drive, a feature update needs about {NeededGb} GB."));
        }

        // Warum nichts angeboten wird, ist die häufigste Frage – deshalb steht der Grund da, wenn er zu lesen ist.
        if (target is null)
        {
            if (PinnedTo is { Length: > 0 } pinned)
            {
                Add(ReadinessCodes.FeatureUpdateBlocked, ReadinessSeverity.Info,
                    $"Policy TargetReleaseVersion keeps this host on {pinned}.");
            }
            else if (UpgradesBlocked)
            {
                Add(ReadinessCodes.FeatureUpdateBlocked, ReadinessSeverity.Info, "Policy DisableOSUpgrade forbids feature updates.");
            }
            else if (Wsus && !Server)
            {
                Add(ReadinessCodes.FeatureUpdateBlocked, ReadinessSeverity.Info,
                    "Updates come from a WSUS: a feature update only shows up once it is approved there.");
            }

            if (Server)
            {
                Add(ReadinessCodes.MediaRequired, ReadinessSeverity.Info);
            }
        }

        foreach (var error in Errors)
        {
            Add(ReadinessCodes.CheckFailed, ReadinessSeverity.Warning, error);
        }

        return new ReleaseReadinessReport(
            DistroId: DistroSupport.WindowsId,
            Codename: Release,
            VersionId: Build,
            TargetName: target,
            Method: target is null ? ReleaseReadinessReport.Methods.None : ReleaseReadinessReport.Methods.Windows,
            UpgradeAvailable: target is not null,
            Findings: findings,
            CheckedAtUtc: nowUtc);
    }

    /// <summary>Zeile fürs Log und für die Zusammenfassung des Auftrags.</summary>
    public string Summarize()
    {
        var where = $"{Product}{(Release is { Length: > 0 } r ? $" {r}" : "")}{(Build is { Length: > 0 } b ? $" (build {b})" : "")}";
        return Offered is { Length: > 0 } offered
            ? $"{where}: Windows Update offers {TargetName(offered)}. AIOPatcher does not run feature updates; start it on the host."
            : $"{where}: no feature update offered.";
    }
}
