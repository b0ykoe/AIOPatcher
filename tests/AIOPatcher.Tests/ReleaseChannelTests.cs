using System.Security.Claims;
using System.Text.Json;
using AIOPatcher.Agent.Platforms.Apt;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Notifications;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Release-Kanal des Distro-Upgrade-Checks: Standard sind nur erschienene Releases (nach trixie kommt noch nichts,
/// forky ist erst testing). Wer Vorabversionen will, stellt den Kanal in den Einstellungen um.
/// </summary>
public sealed class ReleaseChannelTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly ScanSchedule _schedule = new();
    private readonly FeatureFlags _features = new(new AIOPatcherOptions());

    public ReleaseChannelTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    private static ManagedHost Host(Site site, string name, OsFamily os = OsFamily.Linux, bool releaseModule = true) => new()
    {
        Site = site, Name = name, Hostname = name, CertificateThumbprint = name, CertificateExpiresAt = Now.AddYears(1), OsFamily = os,
        ReportedModules = JsonSerializer.Serialize<List<ModuleInfo>>(
        [
            new(AgentModules.System, true, false, [ModuleActions.Describe]),
            .. (releaseModule ? new[] { new ModuleInfo(AgentModules.Release, true, false, [ModuleActions.Check]) } : []),
        ], ModuleJson.Default.ListModuleInfo),
    };

    /// <summary>Was ein Agent vor dem Kanal für einen trixie-Host meldete: forky als nächstes Release.</summary>
    private static ReleaseReadinessReport OldAgentTrixieReport() =>
        new("debian", "trixie", "13", "forky", ReleaseReadinessReport.Methods.Apt, true,
            [new ReadinessFinding(ReadinessCodes.PendingUpdates, ReadinessSeverity.Blocker, "3 update(s) pending")], Now);

    // --- Release-Liste ---------------------------------------------------------------------------

    [Fact]
    public void Debian_Stable_StopsAtTheNewestReleasedVersion()
    {
        Assert.Equal("trixie", DistroReleases.NextDebian("bookworm"));
        Assert.Null(DistroReleases.NextDebian("trixie")); // forky ist noch testing
        Assert.Equal("forky", DistroReleases.NextDebian("trixie", includePrerelease: true));
        Assert.Equal("trixie", DistroReleases.NextDebian("bookworm", includePrerelease: true)); // erst das stabile

        Assert.True(DistroReleases.IsDebianPrerelease("forky"));
        Assert.False(DistroReleases.IsDebianPrerelease("trixie"));
        Assert.False(DistroReleases.IsDebianPrerelease(null));
        // Genau ein Codename ist "noch nicht erschienen", und er steht am Ende
        Assert.Single(DistroReleases.Debian, d => !d.Released);
        Assert.False(DistroReleases.Debian[^1].Released);
    }

    [Theory]
    [InlineData("stable", "stable")]
    [InlineData("prerelease", "prerelease")]
    [InlineData(null, "stable")]
    [InlineData("", "stable")]
    [InlineData("beta", "stable")]
    public void UnknownChannel_MeansStable(string? channel, string expected) => Assert.Equal(expected, ReleaseChannels.Normalize(channel));

    // --- Auswertung im Agent ---------------------------------------------------------------------

    [Fact]
    public void PrereleaseTarget_IsMarkedAndWarned()
    {
        var report = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(
            DistroId: "debian", Codename: "trixie", VersionId: "13", TargetName: "forky", TargetIsPrerelease: true), Now);

        Assert.True(report.UpgradeAvailable);
        Assert.True(report.TargetIsPrerelease);
        var finding = Assert.Single(report.Findings, f => f.Code == ReadinessCodes.Prerelease);
        Assert.Equal(ReadinessSeverity.Warning, finding.Severity);
        Assert.Contains("Debian testing", finding.Detail);
        Assert.Contains("(pre-release)", ReleaseReadiness.Summarize(report));
    }

    [Fact]
    public void UbuntuDevelopmentRelease_IsNamedAsSuch()
    {
        var report = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(
            DistroId: "ubuntu", Codename: "questing", VersionId: "25.10", TargetName: "26.04", TargetIsPrerelease: true), Now);

        Assert.Contains("Ubuntu development release", Assert.Single(report.Findings, f => f.Code == ReadinessCodes.Prerelease).Detail);
    }

    [Fact]
    public void StableTarget_HasNoPrereleaseNote()
    {
        var report = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(DistroId: "debian", Codename: "bookworm", VersionId: "12", TargetName: "trixie"), Now);

        Assert.False(report.TargetIsPrerelease);
        Assert.DoesNotContain(report.Findings, f => f.Code == ReadinessCodes.Prerelease);
        Assert.DoesNotContain("pre-release", ReleaseReadiness.Summarize(report));
    }

    // --- Zuschnitt auf den Kanal (Server) --------------------------------------------------------

    [Fact]
    public void Stable_DropsTestingTargetOfOldAgents_KeepsTheOtherFindings()
    {
        var report = OldAgentTrixieReport().ForChannel(ReleaseChannels.Stable);

        Assert.Null(report.TargetName);
        Assert.False(report.UpgradeAvailable);
        Assert.False(report.TargetIsPrerelease);
        Assert.Single(report.Findings, f => f.Code == ReadinessCodes.PendingUpdates);
    }

    [Fact]
    public void Stable_DropsPrereleaseTargetAndItsNote()
    {
        var prerelease = ReleaseReadiness.Evaluate(new ReleaseReadiness.Inputs(
            DistroId: "ubuntu", Codename: "questing", VersionId: "25.10", TargetName: "26.04", TargetIsPrerelease: true), Now);

        var report = prerelease.ForChannel(ReleaseChannels.Stable);

        Assert.Null(report.TargetName);
        Assert.DoesNotContain(report.Findings, f => f.Code == ReadinessCodes.Prerelease);
    }

    [Fact]
    public void Prerelease_KeepsTheTargetAndMarksIt()
    {
        var report = OldAgentTrixieReport().ForChannel(ReleaseChannels.Prerelease);

        Assert.Equal("forky", report.TargetName);
        Assert.True(report.UpgradeAvailable);
        Assert.True(report.TargetIsPrerelease);
    }

    [Fact]
    public void StableTargets_AreNotTouched()
    {
        var bookworm = new ReleaseReadinessReport("debian", "bookworm", "12", "trixie", ReleaseReadinessReport.Methods.Apt, true, [], Now);
        var jammy = new ReleaseReadinessReport("ubuntu", "jammy", "22.04", "24.04.3 LTS", ReleaseReadinessReport.Methods.DoReleaseUpgrade, true, [], Now);

        Assert.Same(bookworm, bookworm.ForChannel(ReleaseChannels.Stable));
        Assert.Same(bookworm, bookworm.ForChannel(ReleaseChannels.Prerelease));
        Assert.Same(jammy, jammy.ForChannel(ReleaseChannels.Stable));
    }

    [Fact]
    public async Task Report_FollowsTheChannel_AlsoForReportsStoredBefore()
    {
        var site = new Site { Name = "Home" };
        var host = Host(site, "deb13");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        await ReleaseServerModule.StoreAsync(_db, host.Id, OldAgentTrixieReport(), CancellationToken.None);

        var stable = await ReportEndpoints.BuildReleaseAsync(_db, new AIOPatcherOptions(), _features, null, ReleaseChannels.Stable, CancellationToken.None);
        var row = Assert.Single(stable.Hosts);
        Assert.Null(row.TargetName);
        Assert.False(row.UpgradeAvailable);
        Assert.Equal(1, row.Blockers);
        Assert.Equal(1, stable.Summary.Newest);
        Assert.Equal(ReleaseChannels.Stable, stable.Channel);

        var prerelease = await ReportEndpoints.BuildReleaseAsync(_db, new AIOPatcherOptions(), _features, null, ReleaseChannels.Prerelease, CancellationToken.None);
        row = Assert.Single(prerelease.Hosts);
        Assert.Equal("forky", row.TargetName);
        Assert.True(row.TargetIsPrerelease);
        Assert.Equal(1, prerelease.Summary.UpgradeAvailable);
        Assert.Contains("forky (pre-release)", ReportEndpoints.ToCsv(prerelease));
    }

    // --- Auftrag an den Agent --------------------------------------------------------------------

    [Theory]
    [InlineData(null, "stable")]
    [InlineData("prerelease", "prerelease")]
    public void CheckTask_CarriesTheChannel(string? stored, string expected)
    {
        _schedule.Use(new ScanSettingsRecord { ReleaseChannel = stored });
        var host = Host(new Site { Name = "Home" }, "deb");
        var downloads = new AgentDownloads(new AIOPatcherOptions { DataDirectory = Path.Combine(Path.GetTempPath(), "aiopatcher-tests", Guid.NewGuid().ToString("N")) });
        var context = new ModuleContext(_db, new Notifier(), _features, downloads, null, Now,
            new Dictionary<(string, string), DateTime>(), _schedule);

        var task = new ReleaseServerModule().Due(host, context, null);

        Assert.NotNull(task);
        Assert.Equal(expected, PullJsonContext.FromElement(task.Payload, PullJsonContext.Default.ReleaseCheckRequest)?.Channel);
    }

    // --- Einstellung -----------------------------------------------------------------------------

    [Fact]
    public async Task ChangingTheChannel_AsksCapableLinuxHostsForAFreshCheck()
    {
        var site = new Site { Name = "Home" };
        var linux = Host(site, "deb");
        var old = Host(site, "old", releaseModule: false);
        var windows = Host(site, "win", OsFamily.Windows);
        _db.Hosts.AddRange(linux, old, windows);
        await _db.SaveChangesAsync();
        var admin = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin")], "test"));
        var audit = new AuditLog(_db, new Microsoft.AspNetCore.Http.HttpContextAccessor());

        var bad = await ScanSettingsEndpoints.SaveReleaseChannelAsync(new("beta"), admin, _db, audit, _schedule, _features, default);
        Assert.IsNotType<Ok<ScanSettingsEndpoints.ScanSettingsDto>>(bad);

        // Unverändert ("stable" ist der Standard): keine neue Prüfung
        await ScanSettingsEndpoints.SaveReleaseChannelAsync(new(ReleaseChannels.Stable), admin, _db, audit, _schedule, _features, default);
        Assert.Null(linux.ReleaseCheckRequestedAt);

        var ok = await ScanSettingsEndpoints.SaveReleaseChannelAsync(new(ReleaseChannels.Prerelease), admin, _db, audit, _schedule, _features, default);
        Assert.Equal(ReleaseChannels.Prerelease, Assert.IsType<Ok<ScanSettingsEndpoints.ScanSettingsDto>>(ok).Value!.ReleaseChannel);
        Assert.Equal(ReleaseChannels.Prerelease, _schedule.ReleaseChannel);
        Assert.NotNull(linux.ReleaseCheckRequestedAt);
        Assert.Null(old.ReleaseCheckRequestedAt); // Agent kann release.check nicht
        Assert.Null(windows.ReleaseCheckRequestedAt);

        await ScanSettingsEndpoints.SaveReleaseChannelAsync(new(ReleaseChannels.Stable), admin, _db, audit, _schedule, _features, default);
        Assert.Null((await _db.ScanSettings.SingleAsync()).ReleaseChannel); // Standard wird nicht gespeichert
        Assert.Equal(ReleaseChannels.Stable, _schedule.ReleaseChannel);
    }
}
