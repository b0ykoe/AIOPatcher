using System.Text.Json;
using AIOPatcher.Agent.Platforms.Apt;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using AIOPatcher.Server.Services.Notifications;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Probelauf vor dem Release-Upgrade (release.preview): Er rechnet mit den Quellen des nächsten Releases durch, was
/// passieren würde, und ändert am Host nichts. Hier geht es um das Lesen der apt-Ausgabe und um den Weg durch den
/// Server (anfordern, speichern, in der Liste zeigen) – der Lauf selbst braucht ein Debian.
/// </summary>
public sealed class ReleasePreviewTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };

    public ReleasePreviewTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // --- Ausgabe von apt lesen ------------------------------------------------------------------

    /// <summary>Gezählt wird an "Inst" und "Remv": mit alter Version ist es ein Update, ohne sie ein neues Paket.</summary>
    [Fact]
    public void Simulation_CountsUpgradesNewPackagesAndRemovals()
    {
        const string output = """
            Reading package lists...
            Building dependency tree...
            Calculating upgrade...
            The following packages will be REMOVED:
              libssl1.1 python3-distutils
            Inst libc6 [2.36-9+deb12u7] (2.41-7 Debian:13/stable [amd64])
            Inst libssl3t64 (3.5.1-1 Debian:13/stable [amd64]) []
            Inst base-files [12.4+deb12u10] (13.6 Debian:13/stable [amd64])
            Remv libssl1.1 [1.1.1w-0+deb11u1]
            Remv python3-distutils [3.11.2-3]
            Conf libc6 (2.41-7 Debian:13/stable [amd64])
            1204 upgraded, 48 newly installed, 2 to remove and 3 not upgraded.
            Need to get 1,234 MB of archives.
            After this operation, 567 MB of additional disk space will be used.
            """;

        var changes = ReleasePreviewOutput.Parse(output);

        Assert.Equal(2, changes.Upgraded);
        Assert.Equal(1, changes.Installed);
        Assert.Equal(2, changes.Removed);
        Assert.Equal(3, changes.KeptBack);
        Assert.Equal(["libssl1.1", "python3-distutils"], changes.RemovedPackages);
        Assert.Equal(1_234_000_000, changes.DownloadBytes);
        Assert.Equal(567_000_000, changes.DiskBytes);
        Assert.Empty(changes.Warnings);
    }

    /// <summary>Würde Platz frei, zählt das negativ – und ohne Summenzeile bleibt "zurückgehalten" unbekannt.</summary>
    [Fact]
    public void Simulation_ReadsFreedSpace_AndSurvivesWithoutASummary()
    {
        var freed = ReleasePreviewOutput.Parse("After this operation, 1.5 GB disk space will be freed.");
        Assert.Equal(-1_500_000_000, freed.DiskBytes);
        Assert.Equal(-1, freed.KeptBack);

        var nothing = ReleasePreviewOutput.Parse("");
        Assert.Equal(0, nothing.Upgraded);
        Assert.Equal(0, nothing.DownloadBytes);
        Assert.Equal(-1, nothing.KeptBack);
    }

    /// <summary>Die Warnung vor essenziellen Paketen ist der Befund, der ein Upgrade verbietet: sie muss mitkommen.</summary>
    [Fact]
    public void Simulation_KeepsTheWarningAboutEssentialPackages()
    {
        const string output = """
            WARNING: The following essential packages will be removed.
              init systemd-sysv
            Inst libc6 [2.36-9] (2.41-7 Debian:13/stable [amd64])
            E: Unable to correct problems, you have held broken packages.
            """;

        var changes = ReleasePreviewOutput.Parse(output);

        Assert.Equal(2, changes.Warnings.Count);
        Assert.Contains("essential packages will be removed. init systemd-sysv", changes.Warnings[0]);
        Assert.StartsWith("E: Unable to correct problems", changes.Warnings[1]);
    }

    // --- Weg durch den Server -------------------------------------------------------------------

    /// <summary>Angefordert wird er von Hand, und dann geht er dem täglichen Check vor.</summary>
    [Fact]
    public void RequestedPreview_GoesBeforeTheDailyCheck()
    {
        var options = new AIOPatcherOptions();
        var features = new FeatureFlags(options);
        var module = new ReleaseServerModule();
        var host = Host("deb");

        ModuleContext Context(params (string Module, string Action, DateTime At)[] last) =>
            new(_db, new Notifier(), features, null!, null, Now, last.ToDictionary(l => (l.Module, l.Action), l => l.At));

        // Ohne Anforderung: der gewöhnliche Check
        Assert.Equal(ModuleActions.Check, module.Due(host, Context(), null)?.Action);

        host.ReleasePreviewRequestedAt = Now.AddMinutes(-1);
        Assert.Equal(ModuleActions.Preview, module.Due(host, Context((AgentModules.Release, ModuleActions.Check, Now.AddMinutes(-5))), null)?.Action);

        // Einmal gerechnet, nicht wieder: erst eine neue Anforderung zählt
        Assert.Null(module.Due(host, Context(
            (AgentModules.Release, ModuleActions.Check, Now.AddMinutes(-5)),
            (AgentModules.Release, ModuleActions.Preview, Now)), null));

        host.ReleasePreviewRequestedAt = Now.AddSeconds(30);
        Assert.Equal(ModuleActions.Preview, module.Due(host, Context(
            (AgentModules.Release, ModuleActions.Check, Now.AddMinutes(-5)),
            (AgentModules.Release, ModuleActions.Preview, Now)), null)?.Action);
    }

    /// <summary>Das Ergebnis steht in der Liste: Zahlen, Größen und die Fremdquellen, die jemand umstellen muss.</summary>
    [Fact]
    public async Task StoredPreview_ShowsUpInTheInventory()
    {
        var host = Host("deb");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        await StoreCheckAsync(host, "trixie");

        var preview = new ReleasePreviewReport("bookworm", "trixie", ReleaseReadinessReport.Methods.Apt, true, null,
            1204, 48, 2, 3, 1_234_000_000, 567_000_000, ["libssl1.1", "python3-distutils"],
            [
                new ReleasePreviewSource("https://download.docker.com/linux/debian bookworm", "/etc/apt/sources.list.d/docker.list", "trixie", true, false),
                new ReleasePreviewSource("https://pkg.example.com/repo bookworm", "/etc/apt/sources.list.d/example.list", "trixie", false, false),
                new ReleasePreviewSource("https://deb.debian.org/debian bookworm", "/etc/apt/sources.list", "trixie", true, true),
            ], [], Now);
        await ReleaseServerModule.StorePreviewAsync(_db, host.Id, preview, CancellationToken.None);

        var row = Assert.Single((await BuildAsync()).Hosts);

        Assert.NotNull(row.Preview);
        Assert.True(row.Preview!.Ran);
        Assert.Equal("trixie", row.Preview.TargetName);
        Assert.Equal(1204, row.Preview.Upgraded);
        Assert.Equal(2, row.Preview.Removed);
        Assert.Equal(1_234_000_000, row.Preview.DownloadBytes);

        // Nur die Fremdquellen sind Arbeit; die Quelle der Distribution stellt der Upgrade selbst um
        Assert.Equal(2, row.Preview.Blocking.Count);
        Assert.DoesNotContain(row.Preview.Blocking, s => s.Own);
        Assert.Equal(1, row.Preview.BlockingReady);
    }

    /// <summary>
    /// Den Probelauf gibt es für Debian-Hosts mit einem nächsten Release und einem Agent, der ihn kennt – ohne
    /// Snapshot, ohne lokale Freigabe und ohne den riskanten Upgrade-Schalter. Genau deshalb ist er die Vorarbeit.
    /// </summary>
    [Fact]
    public async Task PreviewAction_NeedsOnlyADebianTargetAndANewEnoughAgent()
    {
        var ready = Host("ready");
        var ubuntu = Host("ubuntu");
        var oldAgent = Host("oldAgent", canPreview: false);
        var newest = Host("newest");
        var windows = Host("win01", OsFamily.Windows, releaseModule: false);
        _db.Hosts.AddRange(ready, ubuntu, oldAgent, newest, windows);
        await _db.SaveChangesAsync();

        await StoreCheckAsync(ready, "trixie");
        await StoreCheckAsync(oldAgent, "trixie");
        await ReleaseServerModule.StoreAsync(_db, ubuntu.Id, new ReleaseReadinessReport("ubuntu", "jammy", "22.04", "24.04.3 LTS",
            ReleaseReadinessReport.Methods.DoReleaseUpgrade, true, [], Now), CancellationToken.None);
        await ReleaseServerModule.StoreAsync(_db, newest.Id, new ReleaseReadinessReport("debian", "forky", "14", null,
            ReleaseReadinessReport.Methods.Apt, false, [], Now), CancellationToken.None);

        var rows = (await BuildAsync()).Hosts.ToDictionary(h => h.Host);

        Assert.True(rows["ready"].PreviewAction.Available);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Method, rows["ubuntu"].PreviewAction.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Agent, rows["oldAgent"].PreviewAction.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NotReady, rows["newest"].PreviewAction.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NotReady, rows["win01"].PreviewAction.Reason);
        Assert.Null(rows["ready"].Preview);

        // Ohne den Schalter „Upgrade-Bereitschaft“ fragt AIOPatcher die Hosts gar nichts
        var off = await BuildAsync(new AIOPatcherOptions { LockedFeatures = nameof(Feature.ReleaseReadiness) });
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.FeatureOff, off.Hosts.Single(h => h.Host == "ready").PreviewAction.Reason);
    }

    /// <summary>Ein unlesbares Ergebnis darf die Liste nicht umbringen.</summary>
    [Fact]
    public async Task BrokenPreviewJson_IsIgnored()
    {
        var host = Host("deb");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        await StoreCheckAsync(host, "trixie");
        var row = await _db.ReleaseReadiness.SingleAsync();
        row.PreviewJson = "{not json";
        row.PreviewAt = Now;
        await _db.SaveChangesAsync();

        Assert.Null(ReleaseServerModule.ParsePreview(row));
        Assert.Null(Assert.Single((await BuildAsync()).Hosts).Preview);
    }

    private ManagedHost Host(string name, OsFamily os = OsFamily.Linux, bool releaseModule = true, bool canPreview = true) => new()
    {
        Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, OsFamily = os, LastSeenAt = Now,
        OsName = os == OsFamily.Linux ? "Debian GNU/Linux 12" : "Windows Server 2022",
        OsVersion = os == OsFamily.Linux ? "12" : "10.0.20348",
        ReportedModules = JsonSerializer.Serialize<List<ModuleInfo>>(
        [
            new(AgentModules.System, true, false, [ModuleActions.Describe]),
            .. (releaseModule
                ? new[]
                {
                    new ModuleInfo(AgentModules.Release, true, false,
                        canPreview ? [ModuleActions.Check, ModuleActions.Upgrade, ModuleActions.Preview] : [ModuleActions.Check, ModuleActions.Upgrade]),
                }
                : []),
        ], ModuleJson.Default.ListModuleInfo),
    };

    private Task StoreCheckAsync(ManagedHost host, string target) =>
        ReleaseServerModule.StoreAsync(_db, host.Id, new ReleaseReadinessReport("debian", "bookworm", "12", target,
            ReleaseReadinessReport.Methods.Apt, true, [], Now), CancellationToken.None);

    private Task<OsInventoryEndpoints.OsInventoryDto> BuildAsync(AIOPatcherOptions? options = null)
    {
        options ??= new AIOPatcherOptions();
        return OsInventoryEndpoints.BuildAsync(_db, options, new FeatureFlags(options), null, ReleaseChannels.Stable, CancellationToken.None);
    }
}
