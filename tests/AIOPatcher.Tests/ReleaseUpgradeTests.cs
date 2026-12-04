using AIOPatcher.Agent;
using AIOPatcher.Agent.Platforms.Apt;
using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>
/// Release-Upgrade auf dem Host: Paketquellen auf das nächste Release umschreiben und die Schranken davor. Angefasst
/// wird nur, was der Distribution gehört – alles andere bleibt stehen, und das Upgrade bricht dann vorher ab.
/// </summary>
public class ReleaseUpgradeTests
{
    [Fact]
    public void Debian_OwnSources_AreSwitchedToTheNextRelease()
    {
        const string list = """
            deb http://deb.debian.org/debian bookworm main contrib
            deb http://deb.debian.org/debian bookworm-updates main
            deb http://security.debian.org/debian-security bookworm-security main
            """;

        var (text, changed) = ReleaseSources.RewriteList(list, "bookworm", "trixie");

        Assert.Equal(3, changed);
        Assert.Contains("deb http://deb.debian.org/debian trixie main contrib", text);
        Assert.Contains("trixie-updates", text);
        Assert.Contains("http://security.debian.org/debian-security trixie-security main", text);
        Assert.DoesNotContain("bookworm", text);
    }

    /// <summary>Fremdquellen, Spiegel und abgeschaltete Zeilen fasst AIOPatcher nicht an.</summary>
    [Fact]
    public void ForeignAndCommentedSources_StayAsTheyAre()
    {
        const string list = """
            deb http://deb.debian.org/debian bookworm main
            deb https://download.docker.com/linux/debian bookworm stable
            deb http://mirror.example.com/debian bookworm main
            # deb http://deb.debian.org/debian bookworm main
            #deb-src http://deb.debian.org/debian bookworm main
            """;

        var (text, changed) = ReleaseSources.RewriteList(list, "bookworm", "trixie");

        Assert.Equal(1, changed);
        Assert.Contains("deb http://deb.debian.org/debian trixie main", text);
        Assert.Contains("download.docker.com/linux/debian bookworm stable", text);
        Assert.Contains("mirror.example.com/debian bookworm main", text);
        Assert.Contains("# deb http://deb.debian.org/debian bookworm main", text);
        Assert.Contains("#deb-src http://deb.debian.org/debian bookworm main", text);
    }

    /// <summary>Optionen in Klammern und mehrere Komponenten verschieben die Suite-Spalte nicht.</summary>
    [Fact]
    public void OptionsInBrackets_DoNotConfuseTheSuiteColumn()
    {
        const string list = "deb [arch=amd64 signed-by=/usr/share/keyrings/debian.gpg] http://deb.debian.org/debian bookworm main non-free-firmware";

        var (text, changed) = ReleaseSources.RewriteList(list, "bookworm", "trixie");

        Assert.Equal(1, changed);
        Assert.Equal("deb [arch=amd64 signed-by=/usr/share/keyrings/debian.gpg] http://deb.debian.org/debian trixie main non-free-firmware", text);
    }

    /// <summary>Suites wie "stable" meinen kein Release: nichts zu tun (sie folgen von selbst).</summary>
    [Fact]
    public void SuitesWithoutACodename_AreLeftAlone()
    {
        var (text, changed) = ReleaseSources.RewriteList("deb http://deb.debian.org/debian stable main", "bookworm", "trixie");

        Assert.Equal(0, changed);
        Assert.Equal("deb http://deb.debian.org/debian stable main", text);
    }

    [Fact]
    public void Deb822_SwitchesEveryDebianStanza()
    {
        const string sources = """
            Types: deb
            URIs: http://deb.debian.org/debian
            Suites: bookworm bookworm-updates
            Components: main
            Signed-By: /usr/share/keyrings/debian-archive-keyring.gpg

            Types: deb
            URIs: https://download.docker.com/linux/debian
            Suites: bookworm
            Components: stable

            Types: deb
            URIs: http://deb.debian.org/debian
            Suites: bookworm-backports
            Components: main
            Enabled: no
            """;

        var (text, changed) = ReleaseSources.RewriteDeb822(sources, "bookworm", "trixie");

        Assert.Equal(2, changed); // bookworm und bookworm-updates im ersten Absatz
        Assert.Contains("Suites: trixie trixie-updates", text);
        Assert.Contains("""
            URIs: https://download.docker.com/linux/debian
            Suites: bookworm
            """, text);
        Assert.Contains("Suites: bookworm-backports", text); // abgeschalteter Absatz
        Assert.Contains("Signed-By: /usr/share/keyrings/debian-archive-keyring.gpg", text);
    }

    /// <summary>Ein Absatz mit gemischten Adressen bleibt ganz: sonst zeigte die Fremdquelle plötzlich aufs neue Release.</summary>
    [Fact]
    public void Deb822_MixedUris_AreNotTouched()
    {
        const string sources = """
            Types: deb
            URIs: http://deb.debian.org/debian http://mirror.example.com/debian
            Suites: bookworm
            Components: main
            """;

        var (text, changed) = ReleaseSources.RewriteDeb822(sources, "bookworm", "trixie");

        Assert.Equal(0, changed);
        Assert.Equal(sources, text);
    }

    /// <summary>Ohne die lokale Freigabe läuft das Upgrade nicht – der Agent fasst den Host gar nicht an.</summary>
    [Fact]
    public async Task WithoutTheLocalPolicy_TheAgentRejectsIt()
    {
        Assert.False(new AgentPolicy().AllowReleaseUpgrade); // ab Werk aus
        if (OperatingSystem.IsWindows())
        {
            return; // das Upgrade gibt es nur auf Linux-Hosts
        }

        var log = new List<string>();
        var request = new ReleaseUpgradeRequest("trixie", ReleaseReadinessReport.Methods.Apt);

        var (outcome, summary) = await DistroUpgrade.RunAsync(request, new AgentPolicy(), log.Add, CancellationToken.None);

        Assert.Equal(JobOutcome.Rejected, outcome);
        Assert.Contains("allowReleaseUpgrade", summary);
        Assert.Contains(log, l => l.Contains("Rejected"));
    }

    [Fact]
    public void PolicySet_TurnsTheSwitchOnForThisHostOnly()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aiop-policy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var policy = AgentPolicy.Set(directory, "allowReleaseUpgrade", "true");

            Assert.True(policy.AllowReleaseUpgrade);
            Assert.True(AgentPolicy.Load(directory).AllowReleaseUpgrade);
            Assert.True(policy.ToReport().AllowReleaseUpgrade);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
