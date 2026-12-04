using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIOPatcher.Agent;
using AIOPatcher.Agent.Platforms.Windows;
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
/// Von Hand nachhelfen (Stufe D): ein Paket aus dem Microsoft Update Catalog installieren und den Komponentenspeicher
/// reparieren. Geprüft wird, was ohne echten Host prüfbar ist: die lokale Policy, welche Adressen und Dateinamen
/// durchgehen, dass der Server Pakete nach ihrer Prüfsumme ablegt und dass aus dem Job der richtige Auftrag wird.
/// </summary>
public sealed class UpdateFixTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aiopatcher-tests", Guid.NewGuid().ToString("N"));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly FeatureFlags _features = new(new AIOPatcherOptions());

    public UpdateFixTests()
    {
        L.Use("en");
        Directory.CreateDirectory(_dir);
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _features.LoadAsync(_db, CancellationToken.None).GetAwaiter().GetResult();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, true);
        }
    }

    // --- Lokale Policy: ab Werk aus, nur auf dem Host einschaltbar -------------------------------------

    [Fact]
    public void Policy_OffByDefault_OnlyLocalSet()
    {
        Assert.False(AgentPolicy.Load(_dir).AllowUpdateFixes);

        var policy = AgentPolicy.Set(_dir, "allowUpdateFixes", "true");
        Assert.True(policy.AllowUpdateFixes);
        Assert.True(AgentPolicy.Load(_dir).AllowUpdateFixes);
        Assert.Throws<ArgumentException>(() => AgentPolicy.Set(_dir, "allowUpdateFixes", "maybe"));

        // Der Server zeigt den Wert nur an; gemeldet wird camelCase.
        var json = JsonSerializer.Serialize(policy.ToReport(), PullJsonContext.Default.AgentPolicyReport);
        Assert.Contains("\"allowUpdateFixes\":true", json);
        Assert.True(PolicyReport.Parse(PolicyReport.Serialize(policy.ToReport()))!.AllowUpdateFixes);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Agent_RejectsWithoutLocalPolicy()
    {
        Assert.Contains("allowUpdateFixes", WindowsServicing.PolicyRejects(new AgentPolicy()));
        Assert.Null(WindowsServicing.PolicyRejects(new AgentPolicy { AllowUpdateFixes = true }));
    }

    // --- Agent: Dateinamen, Exit-Codes, Ausgabe von sfc -----------------------------------------------

    [Theory]
    [InlineData("windows10.0-kb5050009-x64.msu", true)]
    [InlineData("Windows11.0-KB5050009-ARM64.CAB", true)]
    [InlineData("ssu.msu", true)]
    [InlineData("update.exe", false)]
    [InlineData("update.msu.exe", false)]
    [InlineData("C:\\Temp\\update.msu", false)]
    [InlineData("../../etc/passwd.msu", false)]
    [InlineData("up date.msu", false)]
    [InlineData("", false)]
    [SupportedOSPlatform("windows")]
    public void PackageName_OnlyMsuOrCab_AndNeverAPath(string name, bool ok)
    {
        // Agent und Server müssen sich einig sein, sonst lädt der Agent etwas herunter, das er nicht annimmt.
        Assert.Equal(ok, WindowsServicing.IsPackageName(name));
        Assert.Equal(ok, UpdatePackages.IsPackageName(name));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Explain_NamesTheUsualDismProblems()
    {
        Assert.Contains("does not apply to this system", WindowsServicing.Explain(unchecked((int)0x800F081E)));
        Assert.Contains("0x800F081E", WindowsServicing.Explain(unchecked((int)0x800F081E)));
        Assert.Contains("wrong architecture", WindowsServicing.Explain(50));
        Assert.Contains("needs a reboot", WindowsServicing.Explain(WindowsServicing.RebootRequired));
        Assert.Contains("SYSTEM", WindowsServicing.Explain(5));
        // Unbekannt: nur der Code, keine erfundene Erklärung
        Assert.Equal("exit code 0x8BADF00D, see the log", WindowsServicing.Explain(unchecked((int)0x8badf00d)));
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Clean_RemovesTheGapsFromSfcOutput()
    {
        Assert.Equal("Beginning system scan.", WindowsServicing.Clean("\uFEFFB\0e\0g\0i\0n\0n\0i\0n\0g\0 \0s\0y\0s\0t\0e\0m\0 \0s\0c\0a\0n\0.\0"));
        Assert.Equal("plain line", WindowsServicing.Clean("plain line  "));
    }

    // --- Server: nur Microsoft, nur Pakete ------------------------------------------------------------

    [Theory]
    [InlineData("https://catalog.s.download.windowsupdate.com/d/msdownload/update/software/secu/2026/11/windows10.0-kb5050009-x64_abc.msu", null)]
    [InlineData("https://download.windowsupdate.com/c/msdownload/update/software/updt/2026/11/ssu.cab", null)]
    [InlineData("https://download.microsoft.com/download/ssu.msu", null)]
    [InlineData("http://catalog.s.download.windowsupdate.com/update.msu", "https")]
    [InlineData("https://evil.example.com/update.msu", "does not download")]
    [InlineData("https://windowsupdate.com.evil.example/update.msu", "does not download")]
    [InlineData("https://user:pw@download.microsoft.com/update.msu", "https")]
    [InlineData("https://catalog.s.download.windowsupdate.com/d/update.exe", ".msu or .cab")]
    [InlineData("not a url", "https")]
    public void CheckUrl_TakesOnlyMicrosoftPackageLinks(string url, string? expected)
    {
        var problem = UpdatePackages.CheckUrl(url);
        if (expected is null)
        {
            Assert.Null(problem);
        }
        else
        {
            Assert.Contains(expected, problem);
        }
    }

    [Fact]
    public async Task Store_NamesTheFileByItsChecksum_AndFindsItAgain()
    {
        var packages = new UpdatePackages(new AIOPatcherOptions { DataDirectory = _dir });
        var bytes = Encoding.UTF8.GetBytes("not really an update, but it hashes the same way");
        var stored = await packages.StoreAsync(new MemoryStream(bytes), "windows10.0-kb5050009-x64.msu", CancellationToken.None);

        Assert.Equal(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), stored.Sha256);
        Assert.Equal(bytes.Length, stored.Size);
        Assert.Equal("windows10.0-kb5050009-x64.msu", stored.FileName);
        Assert.NotNull(packages.Find(stored.Sha256));

        // Nur die Kennung führt zu einer Datei, nie ein Pfad oder ein Dateiname.
        Assert.Null(packages.Find("../../etc/passwd"));
        Assert.Null(packages.Find(stored.FileName));
        Assert.Null(packages.Find(stored.Sha256.ToUpperInvariant()));

        // Aufräumen nimmt alte Pakete mit, frische nicht.
        Assert.Equal(0, packages.CleanUp(DateTime.UtcNow.AddDays(-1)));
        Assert.Equal(1, packages.CleanUp(DateTime.UtcNow.AddMinutes(1)));
        Assert.Null(packages.Find(stored.Sha256));
    }

    [Fact]
    public async Task Store_RefusesWhatTheAgentWouldNotInstall()
    {
        var packages = new UpdatePackages(new AIOPatcherOptions { DataDirectory = _dir });
        await Assert.ThrowsAsync<AIOPatcher.Server.Services.Integrations.IntegrationException>(
            () => packages.StoreAsync(new MemoryStream([1, 2, 3]), "update.exe", CancellationToken.None));
        await Assert.ThrowsAsync<AIOPatcher.Server.Services.Integrations.IntegrationException>(
            () => packages.StoreAsync(new MemoryStream([]), "update.msu", CancellationToken.None));
    }

    [Theory]
    [InlineData("KB5050009", "KB5050009")]
    [InlineData(" kb5050009 ", "KB5050009")]
    [InlineData("2026-11 Cumulative Update (KB5050009)", null)]
    [InlineData("KB50", null)]
    [InlineData(null, null)]
    public void Kb_KeepsOnlyRealKbNumbers(string? value, string? expected) => Assert.Equal(expected, UpdateFixEndpoints.Kb(value));

    // --- Server: wer darf das überhaupt ---------------------------------------------------------------

    [Fact]
    public void Blocked_NeedsSwitch_Windows_AgentAndHost()
    {
        Assert.Contains("Update packages by hand", Blocked(Host(null), featureOn: false)); // Schalter aus
        Assert.Contains("Windows", Blocked(Host(null, os: OsFamily.Linux), featureOn: true));
        Assert.Contains("cannot do this yet", Blocked(Host(null, action: false), featureOn: true)); // alter Agent
        Assert.Contains("allowUpdateFixes true", Blocked(Host(new AgentPolicyReport("All", AllowUpdateFixes: false)), featureOn: true));
        Assert.Null(Blocked(Host(new AgentPolicyReport("All", AllowUpdateFixes: true)), featureOn: true));
        Assert.Null(Blocked(Host(null), featureOn: true)); // Lite-Agent meldet den Wert nicht: der Agent entscheidet
    }

    // --- Server: aus dem Job wird der Auftrag ---------------------------------------------------------

    [Fact]
    public async Task Job_BecomesAnUpdatesPackageTask_WithTheStoredPackage()
    {
        var host = AddHost(new AgentPolicyReport("All", AllowUpdateFixes: true));
        await _features.SetAsync(_db, Feature.UpdateFixes, true, "admin:tester", CancellationToken.None);
        var package = new UpdatePackageRequest(new string('a', 64), "windows10.0-kb5050009-x64.msu", new string('a', 64), 1234, "KB5050009");
        var job = new PatchJob
        {
            HostId = host.Id, Type = JobType.UpdatePackage, Scope = PatchScope.All, RequestedBy = "admin:tester",
            Payload = JsonSerializer.Serialize(package, PullJsonContext.Default.UpdatePackageRequest),
        };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        var task = await NextTaskAsync(host);
        Assert.NotNull(task);
        Assert.Equal(AgentModules.Updates, task.Module);
        Assert.Equal(ModuleActions.Package, task.Action);
        Assert.Equal(package, PullJsonContext.FromElement(task.Payload, PullJsonContext.Default.UpdatePackageRequest));
        Assert.Equal("/agent/v2/update-package/" + package.Id, package.Path);
        Assert.Equal(JobStatus.Running, job.Status);
    }

    [Fact]
    public async Task RepairJob_BecomesAnUpdatesRepairTask_AndNeedsTheSwitch()
    {
        var host = AddHost(new AgentPolicyReport("All", AllowUpdateFixes: true));
        var job = new PatchJob { HostId = host.Id, Type = JobType.UpdateRepair, Scope = PatchScope.All, RequestedBy = "admin:tester" };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        // Schalter aus: Der Job wird abgelehnt, bevor ihn ein Host sieht.
        var task = await NextTaskAsync(host);
        Assert.Equal(JobStatus.Rejected, job.Status);
        Assert.NotEqual(ModuleActions.Repair, task?.Action);
        Assert.Contains("Update packages by hand", job.Summary);

        await _features.SetAsync(_db, Feature.UpdateFixes, true, "admin:tester", CancellationToken.None);
        var second = new PatchJob { HostId = host.Id, Type = JobType.UpdateRepair, Scope = PatchScope.All, RequestedBy = "admin:tester" };
        _db.Jobs.Add(second);
        await _db.SaveChangesAsync();

        task = await NextTaskAsync(host);
        Assert.NotNull(task);
        Assert.Equal(AgentModules.Updates, task.Module);
        Assert.Equal(ModuleActions.Repair, task.Action);
        Assert.Null(task.Payload);
    }

    // --- Hilfen ---------------------------------------------------------------------------------------

    private static string? Blocked(ManagedHost host, bool featureOn) => UpdateFixEndpoints.Blocked(host, featureOn, ModuleActions.Package);

    private static ManagedHost Host(AgentPolicyReport? policy, bool action = true, OsFamily os = OsFamily.Windows) => new()
    {
        Name = "win1", Hostname = "win1", CertificateThumbprint = "x", CertificateExpiresAt = DateTime.UtcNow.AddYears(2), OsFamily = os,
        ReportedModules = JsonSerializer.Serialize(new List<ModuleInfo>
        {
            new(AgentModules.Updates, true, false,
                action
                    ? [ModuleActions.Scan, ModuleActions.Install, ModuleActions.Reboot, ModuleActions.Change, ModuleActions.Package, ModuleActions.Repair]
                    : [ModuleActions.Scan, ModuleActions.Install, ModuleActions.Reboot, ModuleActions.Change]),
        }, ModuleJsonContext.Default.ListModuleInfo),
        ReportedPolicy = policy is null ? null : PolicyReport.Serialize(policy),
    };

    private ManagedHost AddHost(AgentPolicyReport policy)
    {
        var host = Host(policy);
        host.Site = new Site { Name = "Home" };
        _db.Hosts.Add(host);
        _db.SaveChanges();
        return host;
    }

    private Task<AgentTask?> NextTaskAsync(ManagedHost host) =>
        PullEndpoints.NextTaskAsync(_db, host, new Notifier(), _features,
            new AgentDownloads(new AIOPatcherOptions { DataDirectory = _dir }), null, "9.9.9", DateTime.UtcNow, CancellationToken.None);
}
