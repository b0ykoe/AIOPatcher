using System.Text.Json;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using AIOPatcher.Server.Services.Modules;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Inventar → OS-Inventar: jeder Host mit Betriebssystem, Kernel und dem letzten Stand der Release-Prüfung, dazu die
/// Schnellaktionen. Die Liste ist rein lesend; sie fragt nichts neu an.
/// </summary>
public sealed class OsInventoryTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 4, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateOnly Today = DateOnly.FromDateTime(Now);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };

    public OsInventoryTests()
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

    /// <param name="canUpgrade">Agent meldet auch release.upgrade (älterer Agent kennt nur release.check).</param>
    private ManagedHost Host(string name, OsFamily os = OsFamily.Linux, bool releaseModule = true, string? kernel = null, bool canUpgrade = true) => new()
    {
        Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, OsFamily = os, LastSeenAt = Now,
        OsName = os == OsFamily.Linux ? "Debian GNU/Linux 12" : "Windows Server 2022", OsVersion = os == OsFamily.Linux ? "12" : "10.0.20348",
        KernelVersion = kernel,
        ReportedModules = JsonSerializer.Serialize<List<ModuleInfo>>(
        [
            new(AgentModules.System, true, false, [ModuleActions.Describe]),
            .. (releaseModule
                ? new[] { new ModuleInfo(AgentModules.Release, true, false, canUpgrade ? [ModuleActions.Check, ModuleActions.Upgrade] : [ModuleActions.Check]) }
                : []),
        ], ModuleJson.Default.ListModuleInfo),
    };

    /// <summary>Immer mit festem Stichtag: Sonst würde die Reihenfolge kippen, sobald ein Release aus der Unterstützung läuft.</summary>
    private Task<OsInventoryEndpoints.OsInventoryDto> BuildAsync(AIOPatcherOptions? options = null)
    {
        options ??= new AIOPatcherOptions();
        return OsInventoryEndpoints.BuildAsync(_db, options, new FeatureFlags(options), null, ReleaseChannels.Stable, CancellationToken.None, Today);
    }

    /// <summary>Jedes Betriebssystem steht in der Liste; Arbeit zuerst, Windows (ohne Release-Pfad) zuletzt.</summary>
    [Fact]
    public async Task Inventory_ListsEveryHost_WorkFirstAndWindowsLast()
    {
        var blocked = Host("blocked", kernel: "6.1.0-28-amd64");
        var ready = Host("ready");
        var never = Host("never");
        var windows = Host("win01", OsFamily.Windows, releaseModule: false);
        _db.Hosts.AddRange(blocked, ready, never, windows);
        await _db.SaveChangesAsync();

        await ReleaseServerModule.StoreAsync(_db, blocked.Id, new ReleaseReadinessReport("debian", "bookworm", "12", "trixie",
            ReleaseReadinessReport.Methods.Apt, true, [new ReadinessFinding(ReadinessCodes.HeldPackages, ReadinessSeverity.Blocker, "linux-image-amd64")], Now), CancellationToken.None);
        await ReleaseServerModule.StoreAsync(_db, ready.Id, new ReleaseReadinessReport("debian", "bookworm", "12", "trixie",
            ReleaseReadinessReport.Methods.Apt, true, [], Now), CancellationToken.None);

        var inventory = await BuildAsync();

        Assert.True(inventory.ReleaseChecks);
        Assert.Equal(new[] { "blocked", "ready", "never", "win01" }, inventory.Hosts.Select(h => h.Host).ToArray());
        Assert.Equal(4, inventory.Summary.Hosts);
        Assert.Equal(3, inventory.Summary.Linux);
        Assert.Equal(1, inventory.Summary.Blocked);
        Assert.Equal(1, inventory.Summary.Ready);
        Assert.Equal(1, inventory.Summary.Unchecked); // nur Linux zählt; Windows hat keinen Release-Pfad

        var first = inventory.Hosts[0];
        Assert.Equal("6.1.0-28-amd64", first.Kernel);
        Assert.Equal("Debian GNU/Linux 12", first.Os);
        Assert.Equal("bookworm", first.Codename);
        Assert.Equal("trixie", first.TargetName);
        Assert.Equal(1, first.Blockers);
        Assert.True(first.CanCheck);
        Assert.Single(first.Findings);

        var win = inventory.Hosts[3];
        Assert.False(win.CanCheck);
        Assert.Null(win.CheckedAt);
        Assert.Null(win.TargetName);
        Assert.Equal("10.0.20348", win.OsVersion);
    }

    /// <summary>Schalter „Upgrade-Bereitschaft“ aus: Betriebssystem und Kernel bleiben, Release-Stände nicht.</summary>
    [Fact]
    public async Task Inventory_WithoutReleaseSwitch_KeepsOsButHidesCheck()
    {
        var host = Host("deb", kernel: "6.1.0-28-amd64");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        await ReleaseServerModule.StoreAsync(_db, host.Id, new ReleaseReadinessReport("debian", "bookworm", "12", "trixie",
            ReleaseReadinessReport.Methods.Apt, true, [], Now), CancellationToken.None);

        var inventory = await BuildAsync(new AIOPatcherOptions { LockedFeatures = nameof(Feature.ReleaseReadiness) });

        Assert.False(inventory.ReleaseChecks);
        var row = Assert.Single(inventory.Hosts);
        Assert.Equal("6.1.0-28-amd64", row.Kernel);
        Assert.Null(row.CheckedAt);
        Assert.Null(row.TargetName);
        Assert.False(row.CanCheck);
        Assert.False(row.UpgradeAvailable);
    }

    /// <summary>Schnellaktionen gibt es nur mit Zuordnung zu einer passenden Verbindung – und für Snapshots mit Schalter.</summary>
    [Fact]
    public async Task QuickActions_NeedAMappingAndTheRightConnection()
    {
        var pve = new Integration { Name = "pve", Type = IntegrationType.Proxmox, Enabled = true, BaseUrl = "https://pve.example:8006", ProtectedSecret = "x" };
        var pbs = new Integration { Name = "pbs", Type = IntegrationType.ProxmoxBackup, Enabled = true, BaseUrl = "https://pbs.example:8007", ProtectedSecret = "x" };
        var off = new Integration { Name = "alt", Type = IntegrationType.Proxmox, Enabled = false, BaseUrl = "https://old.example:8006", ProtectedSecret = "x" };
        _db.Integrations.AddRange(pve, pbs, off);

        var mapped = Host("mapped");
        mapped.Integration = pve;
        mapped.ExternalId = "pve/qemu/131";
        var onPbs = Host("onPbs");
        onPbs.Integration = pbs;
        onPbs.ExternalId = "vm/131";
        var disabled = Host("disabled");
        disabled.Integration = off;
        disabled.ExternalId = "old/qemu/7";
        var plain = Host("plain");
        _db.Hosts.AddRange(mapped, onPbs, disabled, plain);
        await _db.SaveChangesAsync();

        var inventory = await BuildAsync();
        var rows = inventory.Hosts.ToDictionary(h => h.Host);

        Assert.True(rows["mapped"].Snapshot.Available);
        Assert.True(rows["mapped"].Backup.Available);
        Assert.Equal("pve", rows["mapped"].Snapshot.Integration);
        Assert.Equal("pve/qemu/131", rows["mapped"].Snapshot.Machine);

        // Proxmox Backup Server liest nur: er legt keine Snapshots an und kennt kein "letztes Backup" dieser VM
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Unsupported, rows["onPbs"].Snapshot.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Unsupported, rows["onPbs"].Backup.Reason);

        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NoMapping, rows["disabled"].Snapshot.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NoMapping, rows["plain"].Snapshot.Reason);
        Assert.False(rows["plain"].Backup.Available);

        // Schalter „Test-Snapshots“ aus: Snapshot geht nicht mehr, das Backup zu lesen schon
        var locked = await BuildAsync(new AIOPatcherOptions { LockedFeatures = nameof(Feature.SnapshotTests) });
        var lockedRows = locked.Hosts.ToDictionary(h => h.Host);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.FeatureOff, lockedRows["mapped"].Snapshot.Reason);
        Assert.True(lockedRows["mapped"].Backup.Available);
    }

    /// <summary>
    /// Release-Upgrade: Es geht nur, wenn alles zusammenkommt – Schalter an, Host bereit und ohne Blocker, Agent kann
    /// es, lokal freigegeben, Snapshot-Weg vorhanden, kein Job unterwegs. Fehlt eines, nennt die Zeile den Grund.
    /// </summary>
    [Fact]
    public async Task Upgrade_NeedsEverythingAtOnce_AndNamesWhatIsMissing()
    {
        var pve = new Integration { Name = "pve", Type = IntegrationType.Proxmox, Enabled = true, BaseUrl = "https://pve.example:8006", ProtectedSecret = "x" };
        _db.Integrations.Add(pve);

        var ready = Mapped("ready", pve);
        var blocked = Mapped("blocked", pve);
        var oldAgent = Mapped("oldAgent", pve, canUpgrade: false);
        var forbidden = Mapped("forbidden", pve);
        forbidden.ReportedPolicy = PolicyReport.Serialize(new AgentPolicyReport("All", AllowReleaseUpgrade: false));
        var unmapped = Host("unmapped");
        var newest = Mapped("newest", pve);
        var busy = Mapped("busy", pve);
        var windows = Host("win01", OsFamily.Windows, releaseModule: false);
        _db.Hosts.AddRange(ready, blocked, oldAgent, forbidden, unmapped, newest, busy, windows);
        await _db.SaveChangesAsync();

        foreach (var host in new[] { ready, oldAgent, forbidden, unmapped, busy })
        {
            await StoreAsync(host, "trixie");
        }

        await StoreAsync(blocked, "trixie", new ReadinessFinding(ReadinessCodes.PendingUpdates, ReadinessSeverity.Blocker, "3 update(s) pending"));
        await ReleaseServerModule.StoreAsync(_db, newest.Id, new ReleaseReadinessReport("debian", "forky", "14", null,
            ReleaseReadinessReport.Methods.Apt, false, [], Now), CancellationToken.None);
        _db.Jobs.Add(new PatchJob { HostId = busy.Id, Type = JobType.Patch, RequestedBy = "admin:test", Status = JobStatus.Queued });
        await _db.SaveChangesAsync();

        var options = new AIOPatcherOptions();
        var features = new FeatureFlags(options);
        await features.SetAsync(_db, Feature.ReleaseUpgrades, true, "admin:test", CancellationToken.None);
        var rows = (await OsInventoryEndpoints.BuildAsync(_db, options, features, null, ReleaseChannels.Stable, CancellationToken.None, Today))
            .Hosts.ToDictionary(h => h.Host);

        Assert.True(rows["ready"].Upgrade.Available);
        Assert.Equal("pve", rows["ready"].Upgrade.Integration);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Blockers, rows["blocked"].Upgrade.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Agent, rows["oldAgent"].Upgrade.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Policy, rows["forbidden"].Upgrade.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NoMapping, rows["unmapped"].Upgrade.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NotReady, rows["newest"].Upgrade.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Busy, rows["busy"].Upgrade.Reason);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.NotReady, rows["win01"].Upgrade.Reason);

        // Ohne Snapshot-Schalter gar nicht, und ohne den Funktionsschalter sowieso nicht
        var withoutSnapshots = new AIOPatcherOptions { LockedFeatures = nameof(Feature.SnapshotTests) };
        var snapshotFlags = new FeatureFlags(withoutSnapshots);
        await snapshotFlags.SetAsync(_db, Feature.ReleaseUpgrades, true, "admin:test", CancellationToken.None);
        var noSnapshot = await OsInventoryEndpoints.BuildAsync(_db, withoutSnapshots, snapshotFlags, null, ReleaseChannels.Stable, CancellationToken.None);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.SnapshotOff, noSnapshot.Hosts.Single(h => h.Host == "ready").Upgrade.Reason);

        var off = await BuildAsync();
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.FeatureOff, off.Hosts.Single(h => h.Host == "ready").Upgrade.Reason);
    }

    /// <summary>Notbremse: Geht der Schalter aus, während ein Upgrade-Job wartet, bekommt der Agent ihn nicht mehr.</summary>
    [Fact]
    public async Task SwitchOffWhileQueued_RejectsTheJob()
    {
        var host = Host("deb");
        _db.Hosts.Add(host);
        await _db.SaveChangesAsync();
        var job = new PatchJob { HostId = host.Id, Type = JobType.ReleaseUpgrade, RequestedBy = "admin:test", Status = JobStatus.Queued };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        var next = await AgentEndpoints.SelectJobAsync(_db, host, null, Now, CancellationToken.None, new FeatureFlags(new AIOPatcherOptions()));

        Assert.Null(next);
        Assert.Equal(JobStatus.Rejected, job.Status);
        Assert.Contains("Run release upgrades", job.Summary);
    }

    /// <summary>Ab Werk ist der Schalter aus, und er zählt als hohes Risiko.</summary>
    [Fact]
    public void ReleaseUpgrades_AreOffByDefault_AndRatedHigh()
    {
        var definition = FeatureFlags.Definitions.Single(d => d.Feature == Feature.ReleaseUpgrades);

        Assert.False(definition.Default);
        Assert.Equal(FeatureRisk.High, definition.Risk);
        Assert.False(new FeatureFlags(new AIOPatcherOptions()).IsOn(Feature.ReleaseUpgrades));
    }

    /// <summary>Der Auftrag im Job trägt Ziel, Weg und Kanal – daran prüft der Host, ob er noch dasselbe meint.</summary>
    [Fact]
    public void UpgradeJob_CarriesTargetAndMethod()
    {
        var job = new PatchJob
        {
            HostId = Guid.NewGuid(),
            Type = JobType.ReleaseUpgrade,
            RequestedBy = "admin:test",
            Payload = JsonSerializer.Serialize(new ReleaseUpgradeRequest("trixie", ReleaseReadinessReport.Methods.Apt, ReleaseChannels.Stable),
                PullJsonContext.Default.ReleaseUpgradeRequest),
        };

        var request = OsInventoryEndpoints.UpgradeOf(job);

        Assert.Equal("trixie", request!.TargetName);
        Assert.Equal(ReleaseReadinessReport.Methods.Apt, request.Method);
        Assert.Null(OsInventoryEndpoints.UpgradeOf(new PatchJob { HostId = job.HostId, Type = JobType.Patch, RequestedBy = "admin:test" }));
    }

    private ManagedHost Mapped(string name, Integration integration, bool canUpgrade = true)
    {
        var host = Host(name, canUpgrade: canUpgrade);
        host.Integration = integration;
        host.ExternalId = $"pve/qemu/{Math.Abs(name.GetHashCode()) % 900 + 100}";
        return host;
    }

    private Task StoreAsync(ManagedHost host, string target, params ReadinessFinding[] findings) =>
        ReleaseServerModule.StoreAsync(_db, host.Id, new ReleaseReadinessReport("debian", "bookworm", "12", target,
            ReleaseReadinessReport.Methods.Apt, true, findings, Now), CancellationToken.None);

    /// <summary>
    /// Support-Ende je Zeile: Es steht auch ohne Release-Prüfung da (aus dem gemeldeten System), zählt in der
    /// Zusammenfassung mit, und ein Release ohne Sicherheitsupdates steht ganz oben – über jedem Blocker.
    /// </summary>
    [Fact]
    public async Task Inventory_ShowsSupportEnd_AndPutsUnsupportedHostsFirst()
    {
        var blocked = Host("aa-blocked");
        var old = Host("zz-old", releaseModule: false);
        old.OsName = "Debian GNU/Linux 11 (bullseye)";
        old.OsVersion = "11";
        var windows = Host("win01", OsFamily.Windows, releaseModule: false);
        _db.Hosts.AddRange(blocked, old, windows);
        await _db.SaveChangesAsync();
        await StoreAsync(blocked, "trixie", new ReadinessFinding(ReadinessCodes.HeldPackages, ReadinessSeverity.Blocker, "linux-image-amd64"));

        var inventory = await BuildAsync();

        // Der nie geprüfte bullseye-Host steht vor dem Host mit Blocker: Für ihn gibt es gar keine Updates mehr.
        Assert.Equal(new[] { "zz-old", "aa-blocked", "win01" }, inventory.Hosts.Select(h => h.Host).ToArray());
        Assert.Equal(1, inventory.Summary.Unsupported);
        Assert.Equal(0, inventory.Summary.SupportEnding);

        var ended = inventory.Hosts[0].Support;
        Assert.Equal(SupportState.Ended, ended?.State);
        Assert.Equal("Debian 11 (bullseye)", ended?.Release);
        Assert.Null(inventory.Hosts[0].CheckedAt); // ohne Release-Prüfung, trotzdem bewertet

        // bookworm: reguläre Unterstützung vorbei, Debian LTS trägt weiter – das ist kein Grund zur Eile.
        Assert.Equal(SupportState.Extended, inventory.Hosts[1].Support?.State);
        Assert.Equal("Debian LTS", inventory.Hosts[1].Support?.Extension);
        // Windows ist genauso dabei: Server 2022 läuft noch bis 2031.
        Assert.Equal(SupportState.Supported, inventory.Hosts[2].Support?.State);
    }

    /// <summary>
    /// Windows gehört in die Release-Prüfung: Der Agent meldet das Feature-Update, das Windows Update anbietet.
    /// Ausgeführt wird es nicht – der Knopf bleibt aus, und zwar mit dem Grund „dieser Weg nicht“.
    /// </summary>
    [Fact]
    public async Task Inventory_ChecksWindowsHosts_ButDoesNotUpgradeThem()
    {
        var windows = Host("win01", OsFamily.Windows, canUpgrade: false);
        windows.OsName = "Windows Server 2022 Standard";
        windows.OsVersion = "21H2 (Build 20348.2849)";
        _db.Hosts.Add(windows);
        await _db.SaveChangesAsync();
        await ReleaseServerModule.StoreAsync(_db, windows.Id, new ReleaseReadinessReport(DistroSupport.WindowsId, "21H2", "20348.2849",
            "Windows Server 2025", ReleaseReadinessReport.Methods.Windows, true,
            [new ReadinessFinding(ReadinessCodes.MediaRequired, ReadinessSeverity.Info)], Now), CancellationToken.None);

        var options = new AIOPatcherOptions();
        var features = new FeatureFlags(options);
        await features.SetAsync(_db, Feature.ReleaseUpgrades, true, "admin:test", CancellationToken.None);
        var row = Assert.Single((await OsInventoryEndpoints.BuildAsync(_db, options, features, null, ReleaseChannels.Stable, CancellationToken.None, Today)).Hosts);

        Assert.True(row.CanCheck); // Agent meldet release.check
        Assert.Equal("Windows Server 2025", row.TargetName);
        Assert.Equal(ReleaseReadinessReport.Methods.Windows, row.Method);
        Assert.True(row.UpgradeAvailable);
        Assert.Single(row.Findings);

        // Kein Upgrade und kein Probelauf über AIOPatcher, und der Grund ist der Weg – nicht der Host.
        Assert.False(row.Upgrade.Available);
        Assert.Equal(OsInventoryEndpoints.QuickActionReasons.Method, row.Upgrade.Reason);
        Assert.False(row.PreviewAction.Available);

        // Support-Ende kommt aus dem Katalog, ganz ohne Agent-Befund.
        Assert.Equal(SupportState.Supported, row.Support?.State);
        Assert.Equal("Windows Server 2022", row.Support?.Release);
    }

    /// <summary>Snapshot-Namen tragen das Präfix, an dem das Aufräumen alte AIOPatcher-Snapshots erkennt.</summary>
    [Fact]
    public void SnapshotName_CarriesThePrefix()
    {
        var name = SnapshotNames.For(Now);

        Assert.StartsWith(SnapshotNames.Prefix, name);
        Assert.Equal("aiop_20261204_120000", name);
    }
}
