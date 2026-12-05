using AIOPatcher.Agent.Platforms.Apt;
using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>
/// Bereitschafts-Check für das nächste Distro-Release: Ausgaben der Systembefehle lesen und daraus die Befunde
/// ableiten. Der Check selbst ändert nichts, daher geht es hier nur um die Regeln.
/// </summary>
public class ReleaseReadinessTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private static ReleaseReadiness.Inputs Debian(Func<ReleaseReadiness.Inputs, ReleaseReadiness.Inputs>? change = null)
    {
        var baseline = new ReleaseReadiness.Inputs(
            DistroId: "debian", Codename: "bookworm", VersionId: "12", TargetName: "trixie",
            RootFreeBytes: 20L * 1024 * 1024 * 1024, BootFreeBytes: 900L * 1024 * 1024);
        return change is null ? baseline : change(baseline);
    }

    private static bool Has(ReleaseReadinessReport report, string code, ReadinessSeverity severity) =>
        report.Findings.Any(f => f.Code == code && f.Severity == severity);

    // --- Pfad und Zielrelease -------------------------------------------------------------------

    [Fact]
    public void Debian_NextRelease_ComesFromTheReleaseList()
    {
        Assert.Equal("trixie", DistroReleases.NextDebian("bookworm"));
        Assert.Equal("bookworm", DistroReleases.NextDebian("bullseye"));
        Assert.Null(DistroReleases.NextDebian("forky")); // neuestes bekanntes
        Assert.Null(DistroReleases.NextDebian("unbekannt"));
        Assert.Null(DistroReleases.NextDebian(null));
    }

    [Fact]
    public void CleanDebian_IsReady()
    {
        var report = ReleaseReadiness.Evaluate(Debian(), Now);

        Assert.True(report.UpgradeAvailable);
        Assert.Equal("trixie", report.TargetName);
        Assert.Equal(ReleaseReadinessReport.Methods.Apt, report.Method);
        Assert.Empty(report.Findings);
        Assert.Equal(0, report.Blockers);
    }

    [Fact]
    public void Ubuntu_UsesItsOwnUpgradeTool()
    {
        var report = ReleaseReadiness.Evaluate(
            new ReleaseReadiness.Inputs(DistroId: "ubuntu", Codename: "jammy", VersionId: "22.04", TargetName: "24.04.3 LTS"), Now);

        Assert.Equal(ReleaseReadinessReport.Methods.DoReleaseUpgrade, report.Method);
        Assert.Equal("24.04.3 LTS", report.TargetName);
    }

    [Fact]
    public void Ubuntu_WithoutUpgradeTool_IsABlocker()
    {
        var report = ReleaseReadiness.Evaluate(
            new ReleaseReadiness.Inputs(DistroId: "ubuntu", Codename: "jammy", TargetName: "24.04 LTS", UpgraderAvailable: false), Now);

        Assert.True(Has(report, ReadinessCodes.UpgraderMissing, ReadinessSeverity.Blocker));
    }

    [Fact]
    public void NewestRelease_ReportsNoUpgrade()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { Codename = "forky", VersionId = "14", TargetName = null }), Now);

        Assert.False(report.UpgradeAvailable);
        Assert.Null(report.TargetName);
        Assert.Contains("newest known release", ReleaseReadiness.Summarize(report));
    }

    [Fact]
    public void Proxmox_GetsItsOwnPathAndNoTarget()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { IsProxmox = true }), Now);

        Assert.Equal(ReleaseReadinessReport.Methods.Proxmox, report.Method);
        Assert.False(report.UpgradeAvailable);
        Assert.True(Has(report, ReadinessCodes.Proxmox, ReadinessSeverity.Warning));
    }

    [Fact]
    public void UnknownDistro_HasNoPath()
    {
        var report = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(DistroId: "alpine", VersionId: "3.20"), Now);

        Assert.Equal(ReleaseReadinessReport.Methods.None, report.Method);
        Assert.False(report.UpgradeAvailable);
        Assert.True(Has(report, ReadinessCodes.UnknownDistro, ReadinessSeverity.Info));
    }

    // --- Blocker --------------------------------------------------------------------------------

    [Fact]
    public void HeldPackages_BlockTheUpgrade()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { HeldPackages = ["docker-ce", "nginx"] }), Now);

        Assert.True(Has(report, ReadinessCodes.HeldPackages, ReadinessSeverity.Blocker));
        Assert.Contains("docker-ce, nginx", report.Findings.Single(f => f.Code == ReadinessCodes.HeldPackages).Detail);
    }

    [Fact]
    public void HalfConfiguredPackagesAndPendingUpdates_BlockTheUpgrade()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { BrokenPackages = ["samba"], PendingUpdates = 12, RebootPending = true }), Now);

        Assert.True(Has(report, ReadinessCodes.BrokenPackages, ReadinessSeverity.Blocker));
        Assert.True(Has(report, ReadinessCodes.PendingUpdates, ReadinessSeverity.Blocker));
        Assert.True(Has(report, ReadinessCodes.RebootPending, ReadinessSeverity.Blocker));
        Assert.Equal(3, report.Blockers);
        Assert.Contains("3 blocker(s)", ReleaseReadiness.Summarize(report));
    }

    [Theory]
    [InlineData(2, ReadinessSeverity.Blocker)]
    [InlineData(4, ReadinessSeverity.Warning)]
    public void LittleSpaceInRoot_IsReported(int freeGb, ReadinessSeverity expected)
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { RootFreeBytes = freeGb * 1024L * 1024 * 1024 }), Now);

        Assert.True(Has(report, ReadinessCodes.DiskRoot, expected));
    }

    [Theory]
    [InlineData(120, ReadinessSeverity.Blocker)]
    [InlineData(300, ReadinessSeverity.Warning)]
    public void LittleSpaceInBoot_IsReported(int freeMb, ReadinessSeverity expected)
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { BootFreeBytes = freeMb * 1024L * 1024 }), Now);

        Assert.True(Has(report, ReadinessCodes.DiskBoot, expected));
    }

    [Fact]
    public void SpaceIsNotJudgedWhenItCouldNotBeRead()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { RootFreeBytes = null, BootFreeBytes = null }), Now);

        Assert.DoesNotContain(report.Findings, f => f.Code is ReadinessCodes.DiskRoot or ReadinessCodes.DiskBoot);
    }

    [Fact]
    public void GrubWithoutInstallDevice_IsABlocker()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { GrubPcInstalled = true, GrubDevices = [] }), Now);

        Assert.True(Has(report, ReadinessCodes.GrubDevice, ReadinessSeverity.Blocker));
    }

    [Fact]
    public void GrubPointingAtAMissingDisk_IsABlocker()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with
        {
            GrubPcInstalled = true,
            GrubDevices = ["/dev/sda", "/dev/sdb"],
            MissingGrubDevices = ["/dev/sdb"],
        }), Now);

        var finding = report.Findings.Single(f => f.Code == ReadinessCodes.GrubDevice);
        Assert.Equal(ReadinessSeverity.Blocker, finding.Severity);
        Assert.Contains("/dev/sdb", finding.Detail);
    }

    [Fact]
    public void GrubIsNotJudgedOnEfiOrInContainers()
    {
        var efi = ReleaseReadiness.Evaluate(Debian(i => i with { GrubPcInstalled = false, GrubDevices = [] }), Now);
        var container = ReleaseReadiness.Evaluate(Debian(i => i with { GrubPcInstalled = true, GrubDevices = [], IsContainer = true }), Now);

        Assert.DoesNotContain(efi.Findings, f => f.Code == ReadinessCodes.GrubDevice);
        Assert.DoesNotContain(container.Findings, f => f.Code == ReadinessCodes.GrubDevice);
        Assert.True(Has(container, ReadinessCodes.Container, ReadinessSeverity.Info));
    }

    [Fact]
    public void PermanentlyBrokenSourcesBlock_TemporaryOnesOnlyWarn()
    {
        var permanent = ReleaseReadiness.Evaluate(Debian(i => i with
        {
            BrokenSources = [new BrokenAptSource("https://example.org/repo bookworm", "404 Not Found", true)],
        }), Now);
        var temporary = ReleaseReadiness.Evaluate(Debian(i => i with
        {
            BrokenSources = [new BrokenAptSource("https://example.org/repo bookworm", "Temporary failure resolving", false)],
        }), Now);

        Assert.True(Has(permanent, ReadinessCodes.BrokenSources, ReadinessSeverity.Blocker));
        Assert.True(Has(temporary, ReadinessCodes.BrokenSources, ReadinessSeverity.Warning));
    }

    // --- Hinweise -------------------------------------------------------------------------------

    [Fact]
    public void RiskyServicesAndSourcesBesideTheRelease_AreNotes()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with
        {
            // Suite, die den Codename nur im Namen trägt: die stellt niemand um, sie zeigt nicht auf das Release
            ForeignSources = [new ReleaseReadiness.ForeignSource("https://pkg.example.com debian-bookworm", "/etc/apt/sources.list.d/example.list")],
            RiskyPackages = ["postgresql-15"],
        }), Now);

        Assert.True(Has(report, ReadinessCodes.ThirdPartySources, ReadinessSeverity.Warning));
        Assert.True(Has(report, ReadinessCodes.RiskyServices, ReadinessSeverity.Warning));
        Assert.Equal(0, report.Blockers);
        Assert.Equal(2, report.Warnings);
        Assert.Contains("ready", ReleaseReadiness.Summarize(report));
        Assert.Contains("2 note(s)", ReleaseReadiness.Summarize(report));
    }

    [Fact]
    public void ThirdPartySourceOnTheOldRelease_BlocksTheDebianUpgrade()
    {
        // Der Auftrag auf dem Host bricht genau daran ab. Also muss es der Check sagen, nicht erst der Job – sonst
        // gilt der Host als bereit und der Server legt für nichts einen Snapshot an.
        var report = ReleaseReadiness.Evaluate(Debian(i => i with
        {
            ForeignSources =
            [
                new ReleaseReadiness.ForeignSource("https://download.docker.com/linux/debian bookworm", "/etc/apt/sources.list.d/docker.list", Blocks: true),
                new ReleaseReadiness.ForeignSource("https://pkg.example.com debian-bookworm", "/etc/apt/sources.list.d/example.list"),
            ],
        }), Now);

        Assert.True(Has(report, ReadinessCodes.ThirdPartySources, ReadinessSeverity.Blocker));
        Assert.Equal(1, report.Blockers);
        var detail = report.Findings.Single(f => f.Code == ReadinessCodes.ThirdPartySources).Detail!;
        Assert.Contains("download.docker.com", detail);
        Assert.DoesNotContain("pkg.example.com", detail); // nur die, die wirklich im Weg steht
        Assert.Contains("trixie", detail);
    }

    [Fact]
    public void ThirdPartySourceOnUbuntu_StaysANote()
    {
        // Ubuntu geht über do-release-upgrade: das Werkzeug schaltet Fremdquellen selbst ab, AIOPatcher fasst keine an.
        var report = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(
            DistroId: "ubuntu", Codename: "jammy", VersionId: "22.04", TargetName: "24.04.3 LTS",
            ForeignSources: [new ReleaseReadiness.ForeignSource("https://download.docker.com/linux/ubuntu jammy", "/etc/apt/sources.list.d/docker.list", Blocks: true)]), Now);

        Assert.True(Has(report, ReadinessCodes.ThirdPartySources, ReadinessSeverity.Warning));
        Assert.Equal(0, report.Blockers);
    }

    [Fact]
    public void BlockersComeFirst()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with
        {
            RiskyPackages = ["mariadb-server"],
            PendingUpdates = 3,
            CheckErrors = ["apt-mark showhold could not be run."],
        }), Now);

        Assert.Equal(
            [ReadinessSeverity.Blocker, ReadinessSeverity.Warning, ReadinessSeverity.Info],
            report.Findings.Select(f => f.Severity));
    }

    [Fact]
    public void FailedChecks_AreReportedAsInfoNotAsAllClear()
    {
        var report = ReleaseReadiness.Evaluate(Debian(i => i with { CheckErrors = ["dpkg --audit could not be run."] }), Now);

        Assert.True(Has(report, ReadinessCodes.CheckFailed, ReadinessSeverity.Info));
        Assert.Equal(0, report.Blockers);
    }

    // --- Ausgaben der Systembefehle -------------------------------------------------------------

    [Fact]
    public void Holds_AreReadFromAptMark()
    {
        var holds = ReleaseReadiness.ParseHolds("nginx\ndocker-ce\n\nnginx\n");

        Assert.Equal(["docker-ce", "nginx"], holds);
    }

    [Fact]
    public void Audit_ReadsTheIndentedPackageNames()
    {
        // dpkg --audit: Erklärung am Rand, darunter eingerückt die betroffenen Pakete
        const string output = """
            The following packages are only half configured, probably due to problems
            configuring them the first time.  The configuration should be retried using
            dpkg --configure <package> or the configure menu option in dselect:
             samba                        SMB/CIFS file, print, and login server
             postfix                      High-performance mail transport agent
            """;

        Assert.Equal(["postfix", "samba"], ReleaseReadiness.ParseAudit(output));
    }

    [Fact]
    public void Audit_WithoutProblems_IsEmpty()
    {
        Assert.Empty(ReleaseReadiness.ParseAudit(""));
        Assert.Empty(ReleaseReadiness.ParseAudit("No packages are in an inconsistent state.\n"));
    }

    [Fact]
    public void ReleaseUpgradeCheck_ReadsTheOfferedRelease()
    {
        Assert.Equal("24.04.3 LTS", ReleaseReadiness.ParseReleaseUpgradeCheck("Checking for a new Ubuntu release\nNew release '24.04.3 LTS' available.\nRun 'do-release-upgrade' to upgrade to it.\n"));
        Assert.Null(ReleaseReadiness.ParseReleaseUpgradeCheck("Checking for a new Ubuntu release\nNo new release found.\n"));
        Assert.Null(ReleaseReadiness.ParseReleaseUpgradeCheck(""));
    }

    [Fact]
    public void GrubDevices_AreReadFromDebconf()
    {
        const string output = """
            * grub-pc/install_devices: /dev/sda, /dev/disk/by-id/ata-QEMU_HARDDISK_QM00001
              grub-pc/install_devices_empty: false
              grub-pc/postrm_purge_boot_grub: false
            """;

        Assert.Equal(["/dev/sda", "/dev/disk/by-id/ata-QEMU_HARDDISK_QM00001"], ReleaseReadiness.ParseGrubDevices(output));
        Assert.Empty(ReleaseReadiness.ParseGrubDevices("* grub-pc/install_devices:\n  grub-pc/install_devices_empty: true"));
        Assert.Empty(ReleaseReadiness.ParseGrubDevices(""));
    }

    [Fact]
    public void ForeignSources_AreOnlyThoseStillPointingAtTheOldRelease()
    {
        var entries = new List<(string File, AptSources.Entry Entry)>
        {
            // Distributionsquellen stellt der Upgrade-Weg selbst um
            ("/etc/apt/sources.list", new AptSources.Entry("https://deb.debian.org/debian", "bookworm")),
            ("/etc/apt/sources.list", new AptSources.Entry("https://security.debian.org/debian-security", "bookworm-security")),
            // Fremdquellen, die am alten Release kleben
            ("/etc/apt/sources.list.d/docker.list", new AptSources.Entry("https://download.docker.com/linux/debian", "bookworm")),
            ("/etc/apt/sources.list.d/pgdg.sources", new AptSources.Entry("https://apt.postgresql.org/pub/repos/apt", "bookworm-pgdg")),
            // Fremdquelle ohne Release-Bezug: die muss niemand umstellen
            ("/etc/apt/sources.list.d/other.list", new AptSources.Entry("https://example.org/repo", "stable")),
            // Suite mit dem Codename im Namen: zeigt nicht auf das Release, blockiert das Upgrade also nicht
            ("/etc/apt/sources.list.d/example.list", new AptSources.Entry("https://pkg.example.com", "debian-bookworm")),
        };

        var foreign = ReleaseReadiness.ForeignSourcesFor(entries, "bookworm");

        Assert.Equal(
            ["https://apt.postgresql.org/pub/repos/apt bookworm-pgdg", "https://download.docker.com/linux/debian bookworm", "https://pkg.example.com debian-bookworm"],
            foreign.Select(f => f.Source));
        Assert.Equal("/etc/apt/sources.list.d/docker.list", foreign.Single(f => f.Source.Contains("docker")).File);

        // Blockierend sind nur die, an denen der Upgrade abbricht ("bookworm", "bookworm-pgdg")
        Assert.Equal(
            ["https://apt.postgresql.org/pub/repos/apt bookworm-pgdg", "https://download.docker.com/linux/debian bookworm"],
            foreign.Where(f => f.Blocks).Select(f => f.Source));
        Assert.True(ReleaseReadiness.PointsAtRelease("bookworm-updates", "bookworm"));
        Assert.False(ReleaseReadiness.PointsAtRelease("debian-bookworm", "bookworm"));
        Assert.False(ReleaseReadiness.PointsAtRelease("stable", "bookworm"));
    }

    [Fact]
    public void ForeignSources_WithoutCodename_AreNotGuessed()
    {
        var entries = new List<(string, AptSources.Entry)> { ("/etc/apt/sources.list.d/x.list", new AptSources.Entry("https://example.org/repo", "bookworm")) };

        Assert.Empty(ReleaseReadiness.ForeignSourcesFor(entries, null));
        Assert.Empty(ReleaseReadiness.ForeignSourcesFor(entries, ""));
    }

    [Fact]
    public void RiskyServices_AreDatabasesPhpFpmAndSambaDc()
    {
        string[] installed =
        [
            "postgresql-15", "postgresql-client-15", "mariadb-server", "php8.2-fpm", "samba-ad-dc",
            "nginx", "curl", "postgresql-common", "php8.2-cli", "libpq5",
        ];

        var risky = ReleaseReadiness.RiskyPackagesIn(installed);

        Assert.Equal(["mariadb-server", "php8.2-fpm", "postgresql-15", "samba-ad-dc"], risky);
    }
}
