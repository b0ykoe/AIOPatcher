using AIOPatcher.Agent;
using AIOPatcher.Agent.Jobs;
using AIOPatcher.Agent.Platforms.Apt;
using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>
/// Nach dem Release-Upgrade: Der Auftrag sagt, was liegen geblieben ist, und das Aufräumen entfernt nur
/// Überbleibsel. Hier geht es um die Bewertung und die Schutzregeln – das Einsammeln selbst braucht ein Debian.
/// </summary>
public class PostUpgradeTests
{
    // --- Was der Auftrag hinterher sagt ---------------------------------------------------------

    /// <summary>Ist alles glatt gelaufen, steht in der Zusammenfassung nichts Zusätzliches.</summary>
    [Fact]
    public void NothingLeftBehind_AddsNothingToTheSummary()
    {
        var clean = new PostUpgradeReport([], [], [], [], 0, true, []);

        Assert.True(clean.Clean);
        Assert.Equal("", clean.Summarize());
    }

    /// <summary>
    /// Die Befunde stehen in der Reihenfolge, in der jemand sie abarbeitet: kaputte Pakete, tote Dienste, neue
    /// Konfigurationsdateien, dann die Nacharbeit. Pfade werden auf den Dateinamen gekürzt.
    /// </summary>
    [Fact]
    public void Findings_AreNamedInTheSummary_WorkFirst()
    {
        var report = new PostUpgradeReport(
            Broken: ["libfoo"],
            FailedServices: ["nginx.service", "postfix.service"],
            ConfigLeftovers: ["/etc/ssh/sshd_config.dpkg-dist", "/etc/sysctl.conf.dpkg-dist"],
            Removable: ["libssl1.1", "python3-distutils", "libicu72"],
            RemovableBytes: 1_900_000_000,
            RebootRequired: true,
            Errors: []);

        var summary = report.Summarize();

        Assert.False(report.Clean);
        Assert.StartsWith(" 1 package(s) half-configured (libfoo); run \"dpkg --configure -a\"", summary);
        Assert.Contains("2 service(s) failed (nginx.service, postfix.service)", summary);
        Assert.Contains("2 new config file(s) next to yours (sshd_config.dpkg-dist, sysctl.conf.dpkg-dist)", summary);
        Assert.Contains("3 package(s) left over from the old release, 1.8 GB", summary);
        Assert.EndsWith(".", summary);
    }

    /// <summary>Lange Listen werden gekürzt, damit die Zusammenfassung (und die Benachrichtigung) lesbar bleibt.</summary>
    [Fact]
    public void LongLists_AreShortened()
    {
        var many = Enumerable.Range(1, 9).Select(i => $"paket-{i}").ToList();

        var summary = new PostUpgradeReport(many, [], [], [], 0, false, []).Summarize();

        Assert.Contains("paket-1, paket-2, paket-3, paket-4, paket-5 and 4 more", summary);
    }

    // --- Aufräumen: die Schutzregeln ------------------------------------------------------------

    /// <summary>Eine gewöhnliche Liste von Überbleibseln darf laufen.</summary>
    [Fact]
    public void Cleanup_AllowsPlainLeftovers()
    {
        const string simulation = """
            Remv libssl1.1 [1.1.1w-0+deb11u1]
            Remv python3-distutils [3.11.2-3]
            Remv libicu72 [72.1-3]
            0 upgraded, 0 newly installed, 3 to remove and 0 not upgraded.
            After this operation, 1.8 GB disk space will be freed.
            """;

        Assert.Null(AptCleanup.Problem(simulation, "6.12.9-1"));
    }

    /// <summary>
    /// Was bleiben muss, bleibt: Kernel, Bootloader, SSH, systemd, der Agent selbst. Sonst wäre der Host nach dem
    /// Aufräumen nicht mehr erreichbar oder käme nicht mehr hoch.
    /// </summary>
    [Theory]
    [InlineData("openssh-server")]
    [InlineData("systemd-sysv")]
    [InlineData("sudo")]
    [InlineData("aiopatcher-agent")]
    [InlineData("grub-efi-amd64")]
    [InlineData("linux-image-amd64")]
    [InlineData("proxmox-kernel-6.8")]
    public void Cleanup_RefusesToRemoveWhatMustStay(string package)
    {
        var problem = AptCleanup.Problem($"Remv {package} [1.0]\nRemv libssl1.1 [1.1]\n", "6.12.9-1");

        Assert.NotNull(problem);
        Assert.Contains(package, problem);
        Assert.True(AptCleanup.IsProtected(package));
        Assert.False(AptCleanup.IsProtected("libssl1.1"));
    }

    /// <summary>Der laufende Kernel darf nie weg, auch wenn apt ihn für unbenötigt hält.</summary>
    [Fact]
    public void Cleanup_RefusesToRemoveTheRunningKernel()
    {
        const string simulation = "Remv linux-image-6.1.0-28-amd64 [6.1.0-28]\nRemv linux-modules-6.1.0-28-amd64 [6.1.0-28]\n";

        var problem = AptCleanup.Problem(simulation, "6.1.0-28");

        Assert.NotNull(problem);
        Assert.Contains("running kernel", problem);

        // Mit einem anderen laufenden Kernel wären es gewöhnliche alte Kernelpakete – die darf das Aufräumen nehmen
        Assert.Null(AptCleanup.Problem(simulation, "6.12.9-1"));
    }

    /// <summary>Warnt apt vor essenziellen Paketen, wird nichts angefasst.</summary>
    [Fact]
    public void Cleanup_StopsAtTheEssentialWarning()
    {
        const string simulation = """
            WARNING: The following essential packages will be removed.
              init systemd-sysv
            Remv init [1.65]
            """;

        var problem = AptCleanup.Problem(simulation, null);

        Assert.NotNull(problem);
        Assert.Contains("essential", problem);
    }

    /// <summary>Würde apt dabei etwas installieren, ist das kein Aufräumen mehr.</summary>
    [Fact]
    public void Cleanup_StopsWhenAptWouldInstallSomething()
    {
        const string simulation = """
            Inst libfoo (1.2 Debian:13/stable [amd64])
            Remv libbar [1.0]
            """;

        var problem = AptCleanup.Problem(simulation, null);

        Assert.NotNull(problem);
        Assert.Contains("not only remove", problem);
    }

    /// <summary>Aufräumen entfernt Pakete: ohne lokale Freigabe lehnt der Host ab, wie beim Entfernen alter Kernel.</summary>
    [Fact]
    public void Cleanup_NeedsAllowSystemChanges()
    {
        var job = new AgentJob(Guid.NewGuid(), JobType.Cleanup, PatchScope.Security, false);

        var rejected = JobExecutor.CheckPolicy(job, new AgentPolicy(AllowSystemChanges: false));
        Assert.NotNull(rejected);
        Assert.Equal(JobOutcome.Rejected, rejected.Outcome);
        Assert.Contains("allowSystemChanges", rejected.Summary);

        Assert.Null(JobExecutor.CheckPolicy(job, new AgentPolicy(AllowSystemChanges: true)));
    }
}
