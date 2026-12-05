using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>
/// Support-Ende der Releases: Welches Release läuft auf dem Host, und bekommt es noch Sicherheitsupdates? Der
/// Stichtag steht in jedem Test fest, damit die Tests nicht mit der Zeit kippen.
/// </summary>
public sealed class DistroSupportTests
{
    /// <summary>Stichtag der Tests: Debian 11 ist durch, 12 in LTS, 13 regulär unterstützt.</summary>
    private static readonly DateOnly Today = new(2026, 12, 5);

    [Fact]
    public void Find_UsesCodenameFromTheReleaseCheck()
    {
        var release = DistroSupport.Find("Debian GNU/Linux 12 (bookworm)", "12", "bookworm");
        Assert.Equal("bookworm", release?.Codename);
        Assert.Equal("Debian 12 (bookworm)", release?.Name);
    }

    [Fact]
    public void Find_FallsBackToTheCodenameInThePrettyName()
    {
        // Host ohne Release-Prüfung: Codename und Version kennt der Server nur aus dem gemeldeten Systemnamen.
        var release = DistroSupport.Find("Debian GNU/Linux 11 (bullseye)", null);
        Assert.Equal("bullseye", release?.Codename);
    }

    [Theory]
    [InlineData("Ubuntu 22.04.5 LTS", "22.04", "jammy")]
    [InlineData("Ubuntu 24.04.1 LTS", "24.04.1", "noble")]
    [InlineData("Ubuntu 25.10", "25.10", "questing")]
    public void Find_MatchesUbuntuByVersion(string osName, string version, string expected)
    {
        Assert.Equal(expected, DistroSupport.Find(osName, version)?.Codename);
    }

    [Theory]
    // Proxmox hat seinen eigenen Zeitplan; die Daten des Debian-Unterbaus wären hier irreführend.
    [InlineData("Proxmox VE", "8.2.4 (Debian GNU/Linux 12 (bookworm))")]
    [InlineData("Proxmox Backup Server", "3.2.7 (Debian GNU/Linux 12 (bookworm))")]
    // Fremde Distributionen: Die Version allein darf nie genügen, sonst wäre CentOS 9 plötzlich Debian 9.
    [InlineData("CentOS Stream 9", "9")]
    [InlineData("Linux Mint 22", "22")]
    [InlineData("Alpine Linux v3.20", "3.20.3")]
    [InlineData("macOS 15.1", "15.1")]
    [InlineData("Linux", "")]
    public void Find_StaysSilentWhenTheDistroIsNotKnown(string osName, string version)
    {
        Assert.Null(DistroSupport.Find(osName, version));
    }

    [Fact]
    public void Evaluate_EndedWhenEvenLtsIsOver()
    {
        var status = DistroSupport.Status("Debian GNU/Linux 11 (bullseye)", "11", "bullseye", Today);
        Assert.Equal(SupportState.Ended, status?.State);
        Assert.Equal(new DateOnly(2026, 8, 31), status?.End);
        Assert.True(status?.Days < 0);
        Assert.Equal("Debian LTS", status?.Extension);
        Assert.False(status?.ExtensionIsPaid);
    }

    [Fact]
    public void Evaluate_ExtendedWhileDebianLtsCarriesTheRelease()
    {
        // Die reguläre Unterstützung ist vorbei, die Quellen liefern aber weiter: nichts zu tun, nur zu wissen.
        var status = DistroSupport.Status("Debian GNU/Linux 12 (bookworm)", "12", "bookworm", Today);
        Assert.Equal(SupportState.Extended, status?.State);
        Assert.Equal(new DateOnly(2026, 7, 11), status?.SecurityEnd);
        Assert.Equal(new DateOnly(2028, 6, 30), status?.End);
    }

    [Fact]
    public void Evaluate_SupportedOnTheCurrentRelease()
    {
        var status = DistroSupport.Status("Debian GNU/Linux 13 (trixie)", "13", "trixie", Today);
        Assert.Equal(SupportState.Supported, status?.State);
    }

    [Fact]
    public void Evaluate_EndingSoonWithinHalfAYear()
    {
        // Ubuntu 24.04: keine Verlängerung ohne Pro, deshalb ist die Schwelle hier genau die Standardunterstützung.
        var release = DistroSupport.Find(null, null, "noble");
        var end = release!.SecurityEnd!.Value;
        Assert.Equal(SupportState.EndingSoon, DistroSupport.Evaluate(release, end.AddDays(-DistroSupport.SoonDays))?.State);
        Assert.Equal(SupportState.Supported, DistroSupport.Evaluate(release, end.AddDays(-DistroSupport.SoonDays - 1))?.State);
        Assert.Equal(SupportState.EndingSoon, DistroSupport.Evaluate(release, end)?.State); // am letzten Tag noch unterstützt
        Assert.Equal(SupportState.Ended, DistroSupport.Evaluate(release, end.AddDays(1))?.State);
    }

    [Fact]
    public void Evaluate_UbuntuProDoesNotCountAsRunningSupport()
    {
        // Ubuntu 20.04: Standardunterstützung seit Mai 2025 vorbei. ESM gäbe es noch, aber nur mit Anmeldung –
        // deshalb ist der Host hier "ohne Unterstützung" und der Hinweis auf Pro nur ein Hinweis.
        var status = DistroSupport.Status("Ubuntu 20.04.6 LTS", "20.04", "focal", Today);
        Assert.Equal(SupportState.Ended, status?.State);
        Assert.Equal(new DateOnly(2025, 5, 31), status?.End);
        Assert.Equal("Ubuntu Pro (ESM)", status?.Extension);
        Assert.True(status?.ExtensionIsPaid);
    }

    [Fact]
    public void Evaluate_NothingForAPrereleaseWithoutDates()
    {
        Assert.Null(DistroSupport.Status("Debian GNU/Linux 14 (forky)", "14", "forky", Today));
        Assert.Null(DistroSupport.Evaluate(null, Today));
    }

    // --- Windows -----------------------------------------------------------------------------------

    [Fact]
    public void Windows_ServerIsFoundByItsProductName()
    {
        var status = DistroSupport.Status("Windows Server 2022 Standard", "21H2 (Build 20348.2849)", "21H2", Today);
        Assert.Equal(SupportState.Supported, status?.State);
        Assert.Equal("Windows Server 2022", status?.Release);
        Assert.Equal(new DateOnly(2031, 10, 14), status?.End);

        // Server 2016 läuft im Januar aus: genau der Fall, für den die Anzeige da ist.
        Assert.Equal(SupportState.EndingSoon, DistroSupport.Status("Windows Server 2016 Datacenter", "1607", null, Today)?.State);
        Assert.Equal(SupportState.Ended, DistroSupport.Status("Windows Server 2012 R2 Standard", "6.3", null, Today)?.State);
    }

    [Fact]
    public void Windows_ClientsDependOnTheEdition()
    {
        // Dasselbe Release, zwei Antworten – und das ist keine Spitzfindigkeit, sondern ein Jahr Unterschied.
        var pro = DistroSupport.Status("Windows 11 Pro", "24H2 (Build 26100.2314)", "24H2", Today);
        Assert.Equal(SupportState.Ended, pro?.State);
        Assert.Equal("Windows 11 24H2", pro?.Release);

        var enterprise = DistroSupport.Status("Windows 11 Enterprise", "24H2 (Build 26100.2314)", "24H2", Today);
        Assert.Equal(SupportState.Supported, enterprise?.State);
        Assert.Equal(new DateOnly(2027, 10, 12), enterprise?.End);

        // Education wird wie Enterprise versorgt, Home wie Pro.
        Assert.Equal(SupportState.Supported, DistroSupport.Status("Windows 11 Education", "24H2", "24H2", Today)?.State);
        Assert.Equal(SupportState.Ended, DistroSupport.Status("Windows 11 Home", "24H2", "24H2", Today)?.State);

        // Windows 10 22H2: für alle Ausgaben dasselbe Datum, und es ist vorbei.
        Assert.Equal(new DateOnly(2025, 10, 14), DistroSupport.Status("Windows 10 Enterprise", "22H2", "22H2", Today)?.End);
    }

    [Theory]
    // LTSC meldet dieselbe Bezeichnung wie das normale Windows, läuft aber viel länger: lieber kein Datum.
    [InlineData("Windows 10 Enterprise LTSC 2021", "21H2")]
    [InlineData("Windows 10 Enterprise LTSB", "1607")]
    // Unbekannte Release-Bezeichnung bzw. unbekanntes Produkt: nicht raten.
    [InlineData("Windows 11 Pro", "20H1")]
    [InlineData("Windows Server 2012 Standard", "6.2")]
    [InlineData("Windows 7 Professional", "6.1")]
    public void Windows_StaysSilentWhenItWouldHaveToGuess(string osName, string version)
    {
        Assert.Null(DistroSupport.Status(osName, version, null, Today));
    }

    [Fact]
    public void Catalog_IsOrderedAndConsistent()
    {
        foreach (var release in DistroSupport.Debian.Concat(DistroSupport.Ubuntu))
        {
            Assert.False(string.IsNullOrWhiteSpace(release.Codename));
            if (release.ExtendedEnd is { } extended)
            {
                Assert.NotNull(release.SecurityEnd);
                Assert.True(extended > release.SecurityEnd, $"{release.Name}: Verlängerung endet nicht nach der regulären Unterstützung.");
            }
        }

        // Debian ist zugleich der Upgrade-Pfad: aufsteigend, nur das letzte Release noch nicht erschienen.
        var debian = DistroSupport.Debian;
        for (var i = 1; i < debian.Count; i++)
        {
            Assert.True(debian[i].SecurityEnd is null || debian[i].SecurityEnd > debian[i - 1].SecurityEnd);
        }

        Assert.Single(debian, d => !d.Released);
        Assert.False(debian[^1].Released);
        Assert.All(DistroSupport.Ubuntu, u => Assert.True(u.Released));
    }
}
