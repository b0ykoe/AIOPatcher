namespace AIOPatcher.Contracts;

/// <summary>
/// Wo ein Release in seiner Lebensdauer steht. Maßgeblich ist das Ende der Unterstützung, die ohne weiteres Zutun
/// gilt: Debian LTS gehört dazu (dieselben Quellen, nichts einzurichten), Ubuntu Pro nicht (muss jemand anmelden).
/// </summary>
public enum SupportState
{
    /// <summary>Sicherheitsunterstützung läuft noch eine Weile.</summary>
    Supported,

    /// <summary>Sie endet in weniger als <see cref="DistroSupport.SoonDays"/> Tagen: Upgrade einplanen.</summary>
    EndingSoon,

    /// <summary>Die reguläre Unterstützung ist vorbei, Debian LTS trägt weiter (weniger Pakete, nicht jede Architektur).</summary>
    Extended,

    /// <summary>Niemand liefert mehr Sicherheitsupdates: offene Lücken bleiben offen.</summary>
    Ended,
}

/// <summary>
/// Ein Release eines Betriebssystems mit seiner Lebensdauer.
/// </summary>
/// <param name="Distro">
/// os-release ID bzw. <see cref="DistroSupport.WindowsId"/>: <see cref="DistroSupport.DebianId"/>,
/// <see cref="DistroSupport.UbuntuId"/> oder <see cref="DistroSupport.WindowsId"/>.
/// </param>
/// <param name="Version">VERSION_ID, z. B. "12", "22.04"; bei Windows das Produkt ("Windows 11", "Windows Server 2022").</param>
/// <param name="Codename">VERSION_CODENAME, z. B. "bookworm", "jammy"; bei Windows die Release-Bezeichnung ("24H2"), bei Server leer.</param>
/// <param name="Released">Schon erschienen; false = Vorabversion (Debian testing), dann gibt es noch keine Daten.</param>
/// <param name="SecurityEnd">Ende der regulären Sicherheitsunterstützung; null = noch kein Zeitplan.</param>
/// <param name="ExtendedEnd">Ende der Verlängerung (Debian LTS bzw. Ubuntu Pro); null = keine bekannt.</param>
/// <param name="BusinessEnd">
/// Nur Windows-Clients: Enterprise und Education werden länger versorgt als Home und Pro. null = für alle Ausgaben
/// dasselbe Datum. <see cref="DistroSupport.Find"/> setzt daraus das passende <paramref name="SecurityEnd"/>.
/// </param>
public sealed record DistroRelease(
    string Distro,
    string Version,
    string Codename,
    bool Released,
    DateOnly? SecurityEnd = null,
    DateOnly? ExtendedEnd = null,
    DateOnly? BusinessEnd = null)
{
    /// <summary>Name für Anzeige und Bericht, z. B. "Debian 12 (bookworm)" oder "Windows 11 24H2".</summary>
    public string Name => Distro == DistroSupport.WindowsId
        ? string.IsNullOrEmpty(Codename) ? Version : $"{Version} {Codename}"
        : $"{(Distro == DistroSupport.UbuntuId ? "Ubuntu" : "Debian")} {Version} ({Codename})";

    /// <summary>Die Verlängerung kostet und muss angemeldet werden (Ubuntu Pro); Debian LTS nicht.</summary>
    public bool ExtensionIsPaid => Distro == DistroSupport.UbuntuId;

    /// <summary>Name der Verlängerung für die Anzeige; null = keine bekannt.</summary>
    public string? ExtensionName => ExtendedEnd is null ? null : ExtensionIsPaid ? "Ubuntu Pro (ESM)" : "Debian LTS";
}

/// <summary>
/// Wie lange bekommt dieses Release noch Sicherheitsupdates? Genau das ist der Grund, überhaupt ein Release-Upgrade
/// zu machen – deshalb steht es im OS-Inventar, im Bericht und auf der Startseite.
/// </summary>
/// <param name="Release">Erkanntes Release, z. B. "Debian 12 (bookworm)".</param>
/// <param name="End">
/// Das maßgebliche Ende: der letzte Tag, an dem der Host ohne weiteres Zutun Sicherheitsupdates bekommt.
/// </param>
/// <param name="Days">Tage bis <paramref name="End"/>; negativ = so lange schon vorbei.</param>
/// <param name="SecurityEnd">Ende der regulären Unterstützung (bei Debian liegt danach noch LTS).</param>
/// <param name="ExtendedEnd">Ende der Verlängerung; null = keine bekannt.</param>
/// <param name="Extension">Name der Verlängerung ("Debian LTS", "Ubuntu Pro (ESM)"); null = keine bekannt.</param>
/// <param name="ExtensionIsPaid">Die Verlängerung muss jemand anmelden und bezahlen: sie trägt nicht von allein.</param>
public sealed record SupportStatus(
    SupportState State,
    string Release,
    DateOnly End,
    int Days,
    DateOnly? SecurityEnd,
    DateOnly? ExtendedEnd,
    string? Extension,
    bool ExtensionIsPaid);

/// <summary>
/// Lebensdauer der Releases von Debian, Ubuntu und Windows, als gepflegte Liste.
/// <para>
/// Bewusst kein Abruf im Netz: Das Dashboard läuft auch ohne Internet, und ein falsch gelesener Fremddienst wäre
/// schlimmer als ein Datum, das jemand von Hand nachträgt. Erscheint ein Release oder ändert eine Distribution ihren
/// Zeitplan, wird es hier angepasst – sonst nirgends.
/// </para>
/// <para>
/// Quellen sind die Zeitpläne der Hersteller selbst (debian.org/releases, wiki.debian.org/LTS,
/// ubuntu.com/about/release-cycle, learn.microsoft.com/lifecycle). Wo nur ein Monat veröffentlicht ist (Ubuntu),
/// steht hier der letzte Tag dieses Monats; die Anzeige ist damit höchstens um Tage zu früh, nie zu spät.
/// </para>
/// </summary>
public static class DistroSupport
{
    public const string DebianId = "debian";
    public const string UbuntuId = "ubuntu";
    public const string WindowsId = "windows";

    /// <summary>
    /// Ab wann „läuft bald ab“ gilt: ein halbes Jahr. So lange braucht es, ein Upgrade zu planen, durchzurechnen und
    /// in ein Wartungsfenster zu legen.
    /// </summary>
    public const int SoonDays = 180;

    /// <summary>
    /// Debian: drei Jahre reguläre Unterstützung, danach zwei Jahre Debian LTS (dieselben Quellen, nichts
    /// einzurichten). Die Reihenfolge ist zugleich der Upgrade-Pfad, den <see cref="DistroReleases.NextDebian"/>
    /// liest: Erscheint ein Release, hier <c>Released</c> auf true setzen und das nächste mit false anhängen.
    /// </summary>
    public static readonly IReadOnlyList<DistroRelease> Debian =
    [
        new(DebianId, "8", "jessie", true, new DateOnly(2018, 6, 17), new DateOnly(2020, 6, 30)),
        new(DebianId, "9", "stretch", true, new DateOnly(2020, 7, 6), new DateOnly(2022, 6, 30)),
        new(DebianId, "10", "buster", true, new DateOnly(2022, 9, 10), new DateOnly(2024, 6, 30)),
        new(DebianId, "11", "bullseye", true, new DateOnly(2024, 8, 14), new DateOnly(2026, 8, 31)),
        new(DebianId, "12", "bookworm", true, new DateOnly(2026, 7, 11), new DateOnly(2028, 6, 30)),
        new(DebianId, "13", "trixie", true, new DateOnly(2028, 8, 9), new DateOnly(2030, 6, 30)),
        new(DebianId, "14", "forky", false),
    ];

    /// <summary>
    /// Ubuntu: LTS fünf Jahre, Zwischenversionen neun Monate. Danach liefert nur noch Ubuntu Pro (ESM) Updates – das
    /// muss jemand anmelden, deshalb zählt es hier nicht als laufende Unterstützung, sondern nur als Hinweis.
    /// </summary>
    public static readonly IReadOnlyList<DistroRelease> Ubuntu =
    [
        new(UbuntuId, "16.04", "xenial", true, new DateOnly(2021, 4, 30), new DateOnly(2026, 4, 30)),
        new(UbuntuId, "18.04", "bionic", true, new DateOnly(2023, 5, 31), new DateOnly(2028, 5, 31)),
        new(UbuntuId, "20.04", "focal", true, new DateOnly(2025, 5, 31), new DateOnly(2030, 5, 31)),
        new(UbuntuId, "22.04", "jammy", true, new DateOnly(2027, 5, 31), new DateOnly(2032, 5, 31)),
        new(UbuntuId, "22.10", "kinetic", true, new DateOnly(2023, 7, 20)),
        new(UbuntuId, "23.04", "lunar", true, new DateOnly(2024, 1, 25)),
        new(UbuntuId, "23.10", "mantic", true, new DateOnly(2024, 7, 11)),
        new(UbuntuId, "24.04", "noble", true, new DateOnly(2029, 5, 31), new DateOnly(2034, 5, 31)),
        new(UbuntuId, "24.10", "oracular", true, new DateOnly(2025, 7, 10)),
        new(UbuntuId, "25.04", "plucky", true, new DateOnly(2026, 1, 15)),
        new(UbuntuId, "25.10", "questing", true, new DateOnly(2026, 7, 9)),
        new(UbuntuId, "26.04", "resolute", true, new DateOnly(2031, 4, 30), new DateOnly(2036, 4, 30)),
        new(UbuntuId, "26.10", "stonking", true, new DateOnly(2027, 7, 31)),
    ];

    /// <summary>
    /// Windows. Maßgeblich ist, bis wann es Sicherheitsupdates gibt – bei Server also das Ende der verlängerten
    /// Unterstützung (bis dahin kommen Updates, das Ende der „Mainstream“-Phase davor ändert daran nichts), bei
    /// Clients das Ende der Wartung des jeweiligen Releases.
    /// <para>
    /// Clients: Enterprise und Education bekommen zwölf Monate länger als Home und Pro – das ist kein Detail,
    /// sondern der Unterschied zwischen „läuft noch ein Jahr“ und „ist vorbei“. Deshalb beide Daten.
    /// </para>
    /// <para>
    /// ESU (Extended Security Updates) steht hier bewusst nicht: Es kostet, muss gebucht werden und hat je nach
    /// Produkt und Kundenart verschiedene Stufen. Ohne Buchung bekommt der Host nichts mehr – genau das sagt die
    /// Anzeige dann auch.
    /// </para>
    /// </summary>
    public static readonly IReadOnlyList<DistroRelease> Windows =
    [
        new(WindowsId, "Windows Server 2012 R2", "", true, new DateOnly(2023, 10, 10)),
        new(WindowsId, "Windows Server 2016", "", true, new DateOnly(2027, 1, 12)),
        new(WindowsId, "Windows Server 2019", "", true, new DateOnly(2029, 1, 9)),
        new(WindowsId, "Windows Server 2022", "", true, new DateOnly(2031, 10, 14)),
        new(WindowsId, "Windows Server 2025", "", true, new DateOnly(2034, 11, 14)),
        new(WindowsId, "Windows 10", "21H2", true, new DateOnly(2023, 6, 13), BusinessEnd: new DateOnly(2024, 6, 11)),
        new(WindowsId, "Windows 10", "22H2", true, new DateOnly(2025, 10, 14)), // letztes Windows-10-Release, alle Ausgaben
        new(WindowsId, "Windows 11", "21H2", true, new DateOnly(2023, 10, 10), BusinessEnd: new DateOnly(2024, 10, 8)),
        new(WindowsId, "Windows 11", "22H2", true, new DateOnly(2024, 10, 8), BusinessEnd: new DateOnly(2025, 10, 14)),
        new(WindowsId, "Windows 11", "23H2", true, new DateOnly(2025, 11, 11), BusinessEnd: new DateOnly(2026, 11, 10)),
        new(WindowsId, "Windows 11", "24H2", true, new DateOnly(2026, 10, 13), BusinessEnd: new DateOnly(2027, 10, 12)),
        new(WindowsId, "Windows 11", "25H2", true, new DateOnly(2027, 10, 12), BusinessEnd: new DateOnly(2028, 10, 10)),
        // 26H2: Microsoft hat den Tag noch nicht genannt; hier der Rhythmus (24 bzw. 36 Monate, zweiter Dienstag).
        new(WindowsId, "Windows 11", "26H2", true, new DateOnly(2028, 10, 10), BusinessEnd: new DateOnly(2029, 10, 9)),
    ];

    /// <summary>
    /// Welches Release läuft hier? Erst der gemeldete Codename (den kennt die Release-Prüfung genau), dann die
    /// Version, zuletzt der Codename im Klartext des Systemnamens ("Debian GNU/Linux 12 (bookworm)").
    /// <para>
    /// Null, wenn die Distribution nicht zu erkennen ist. Die Version allein genügt nie: "12" wäre sonst auch für
    /// CentOS 12 oder Alpine Debian 12. Proxmox VE/PBS bleibt ebenfalls außen vor – es hat seinen eigenen Zeitplan,
    /// und die Daten des Debian-Unterbaus wären dort irreführend.
    /// </para>
    /// </summary>
    /// <param name="osName">Was der Agent als System meldet (PRETTY_NAME, "Proxmox VE" bzw. der Windows-Produktname).</param>
    /// <param name="version">VERSION_ID, z. B. "12", "22.04"; bei Windows "24H2 (Build 26100.2314)".</param>
    /// <param name="codename">VERSION_CODENAME bzw. Windows-Release, wenn bekannt (aus der Release-Prüfung).</param>
    public static DistroRelease? Find(string? osName, string? version, string? codename = null)
    {
        var text = $"{osName} {version} {codename}";
        if (Mentions(text, "proxmox"))
        {
            return null;
        }

        if (Mentions(text, WindowsId))
        {
            return FindWindows(text, osName ?? "");
        }

        var releases = Mentions(text, UbuntuId) ? Ubuntu : Mentions(text, DebianId) ? Debian : null;
        if (releases is null)
        {
            // Ohne Distribution im Klartext bleibt nur ein Codename, der zu genau einer Distribution gehört.
            return ByCodename(Debian, codename) ?? ByCodename(Ubuntu, codename);
        }

        return ByCodename(releases, codename)
               ?? ByVersion(releases, version)
               ?? releases.FirstOrDefault(r => Mentions(text, r.Codename));
    }

    /// <summary>
    /// Windows: Server am Produktnamen ("Windows Server 2022"), Clients am Produkt plus Release-Bezeichnung
    /// ("Windows 11" + "24H2"). Bei Enterprise und Education zählt das längere Datum.
    /// <para>
    /// LTSC/LTSB bleibt außen vor: Diese Ausgaben melden dieselbe Release-Bezeichnung wie das normale Windows
    /// (LTSC 2021 meldet 21H2), laufen aber viel länger. Lieber kein Datum als ein Datum, das Jahre zu früh warnt.
    /// </para>
    /// </summary>
    private static DistroRelease? FindWindows(string text, string osName)
    {
        if (Mentions(text, "LTSC") || Mentions(text, "LTSB"))
        {
            return null;
        }

        var found = Mentions(osName, "server")
            ? Windows.FirstOrDefault(r => r.Version.StartsWith("Windows Server", StringComparison.Ordinal) && Contains(osName, r.Version))
            : Windows.FirstOrDefault(r => !r.Version.StartsWith("Windows Server", StringComparison.Ordinal)
                                          && Contains(osName, r.Version) && Mentions(text, r.Codename));
        if (found is null)
        {
            return null;
        }

        // Enterprise und Education werden länger versorgt; Home und Pro nicht.
        return found.BusinessEnd is { } longer && (Mentions(osName, "enterprise") || Mentions(osName, "education"))
            ? found with { SecurityEnd = longer }
            : found;
    }

    private static bool Contains(string text, string value) => text.Contains(value, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Bewertung für Anzeige und Bericht; null = kein Datum bekannt (unbekanntes Release oder noch kein Zeitplan),
    /// dann zeigt das Dashboard dazu nichts an.
    /// </summary>
    public static SupportStatus? Evaluate(DistroRelease? release, DateOnly today)
    {
        if (release?.SecurityEnd is not { } securityEnd)
        {
            return null;
        }

        // Ubuntu Pro trägt nicht von allein: ohne Anmeldung endet es mit der regulären Unterstützung.
        var end = release.ExtensionIsPaid ? securityEnd : release.ExtendedEnd ?? securityEnd;
        var days = end.DayNumber - today.DayNumber;
        var state = days < 0 ? SupportState.Ended
            : days <= SoonDays ? SupportState.EndingSoon
            : today > securityEnd ? SupportState.Extended
            : SupportState.Supported;
        return new SupportStatus(state, release.Name, end, days, securityEnd, release.ExtendedEnd,
            release.ExtensionName, release.ExtensionIsPaid);
    }

    /// <summary>Erkennen und bewerten in einem Schritt (so rufen es die Endpunkte auf).</summary>
    public static SupportStatus? Status(string? osName, string? version, string? codename, DateOnly today) =>
        Evaluate(Find(osName, version, codename), today);

    private static DistroRelease? ByCodename(IReadOnlyList<DistroRelease> releases, string? codename) =>
        string.IsNullOrWhiteSpace(codename)
            ? null
            : releases.FirstOrDefault(r => string.Equals(r.Codename, codename.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Version genau oder als Vorsilbe ("22.04.3" ist 22.04, "12.5" ist 12).</summary>
    private static DistroRelease? ByVersion(IReadOnlyList<DistroRelease> releases, string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var value = version.Trim();
        return releases.FirstOrDefault(r => value == r.Version || value.StartsWith(r.Version + ".", StringComparison.Ordinal));
    }

    /// <summary>
    /// Kommt das Wort als eigenes Wort im Text vor? Nicht als Teil eines längeren Wortes, damit ein Name wie
    /// "Debiannet" oder "trixiefoo" nicht als Treffer zählt.
    /// </summary>
    private static bool Mentions(string text, string word)
    {
        if (string.IsNullOrEmpty(word))
        {
            return false; // ein leerer Suchbegriff passt sonst irgendwo
        }

        var index = text.IndexOf(word, StringComparison.OrdinalIgnoreCase);
        while (index >= 0)
        {
            var before = index == 0 || !char.IsLetterOrDigit(text[index - 1]);
            var afterAt = index + word.Length;
            var after = afterAt >= text.Length || !char.IsLetterOrDigit(text[afterAt]);
            if (before && after)
            {
                return true;
            }

            index = text.IndexOf(word, index + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
