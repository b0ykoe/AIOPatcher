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

    private ManagedHost Host(string name, OsFamily os = OsFamily.Linux, bool releaseModule = true, string? kernel = null) => new()
    {
        Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, OsFamily = os, LastSeenAt = Now,
        OsName = os == OsFamily.Linux ? "Debian GNU/Linux 12" : "Windows Server 2022", OsVersion = os == OsFamily.Linux ? "12" : "10.0.20348",
        KernelVersion = kernel,
        ReportedModules = JsonSerializer.Serialize<List<ModuleInfo>>(
        [
            new(AgentModules.System, true, false, [ModuleActions.Describe]),
            .. (releaseModule ? new[] { new ModuleInfo(AgentModules.Release, true, false, [ModuleActions.Check]) } : []),
        ], ModuleJson.Default.ListModuleInfo),
    };

    private Task<OsInventoryEndpoints.OsInventoryDto> BuildAsync(AIOPatcherOptions? options = null)
    {
        options ??= new AIOPatcherOptions();
        return OsInventoryEndpoints.BuildAsync(_db, options, new FeatureFlags(options), null, ReleaseChannels.Stable, CancellationToken.None);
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

    /// <summary>Snapshot-Namen tragen das Präfix, an dem das Aufräumen alte AIOPatcher-Snapshots erkennt.</summary>
    [Fact]
    public void SnapshotName_CarriesThePrefix()
    {
        var name = SnapshotNames.For(Now);

        Assert.StartsWith(SnapshotNames.Prefix, name);
        Assert.Equal("aiop_20261204_120000", name);
    }
}
