using AIOPatcher.Agent;
using AIOPatcher.Agent.Inventory;
using AIOPatcher.Agent.Jobs;
using AIOPatcher.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

public class JobExecutorTests
{
    private sealed class FakeInventory(bool rebootRequired, IReadOnlyList<AvailableUpdate>? updates) : IPlatformInventory
    {
        public Task<SystemInfo> GetSystemInfoAsync(CancellationToken ct) =>
            Task.FromResult(new SystemInfo("Debian", "13", "6.12", rebootRequired, false));

        public Task<IReadOnlyList<AvailableUpdate>?> ScanUpdatesAsync(CancellationToken ct) => Task.FromResult(updates);
    }

    private sealed class FakePatcher(bool success = true) : IPatchPlatform
    {
        public int PatchCalls { get; private set; }
        public PatchScope? LastScope { get; private set; }
        public IReadOnlyList<string>? LastHolds { get; private set; }
        public bool? LastFix { get; private set; }
        public bool? LastRemoveKernels { get; private set; }

        public Task<PatchOutcome> PatchAsync(PatchScope scope, IReadOnlyList<string> holds, PatchOptions options, Action<string> log, CancellationToken ct)
        {
            PatchCalls++;
            LastScope = scope;
            LastHolds = holds;
            LastFix = options.FixBrokenSources;
            LastRemoveKernels = options.RemoveOldKernels;
            return Task.FromResult(new PatchOutcome(success, success ? "3 upgraded, 0 newly installed, 0 to remove" : "apt-get exited with code 100."));
        }

        public Task<bool> RequestRebootAsync(Action<string> log, CancellationToken ct) => Task.FromResult(true);
    }

    private static readonly AvailableUpdate[] Remaining = [new("libfoo", "1", "2", true, "Debian-Security")];

    private static Task<JobExecutionResult> Run(AgentJob job, AgentPolicy policy, FakePatcher patcher, bool rebootRequired = false, IReadOnlyList<AvailableUpdate>? updates = null) =>
        new JobExecutor(new FakeInventory(rebootRequired, updates ?? []), patcher, NullLogger<JobExecutor>.Instance)
            .ExecuteAsync(job, policy, _ => { }, CancellationToken.None);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)] // policy.json allowSourceFixes: false hat Vorrang
    [InlineData(false, true, false)] // Schalter im Dashboard aus
    public async Task Patch_FixBrokenSources_OnlyWhenServerAndPolicyAllow(bool requested, bool policyAllows, bool expected)
    {
        var patcher = new FakePatcher();
        await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.All, false, FixBrokenSources: requested), new AgentPolicy(AllowSourceFixes: policyAllows), patcher);

        Assert.Equal(expected, patcher.LastFix);
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)] // policy.json allowSystemChanges: false hat Vorrang
    [InlineData(false, true, false)] // Schalter im Dashboard aus
    public async Task Patch_RemoveOldKernels_OnlyWhenServerAndPolicyAllow(bool requested, bool policyAllows, bool expected)
    {
        var patcher = new FakePatcher();
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.All, false, RemoveOldKernels: requested),
            new AgentPolicy(AllowSystemChanges: policyAllows), patcher);

        Assert.Equal(expected, patcher.LastRemoveKernels);
        // Abgelehnt wird mit Begründung, nicht stillschweigend
        Assert.Equal(requested && !policyAllows, result.Summary.Contains("allowSystemChanges", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Patch_RebootRequiredAndAllowed_RequestsReboot()
    {
        var patcher = new FakePatcher();
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.Security, AllowReboot: true), new AgentPolicy(), patcher, rebootRequired: true, updates: Remaining);

        Assert.Equal(JobOutcome.Succeeded, result.Outcome);
        Assert.True(result.RebootRequested);
        Assert.Equal(PatchScope.Security, patcher.LastScope);
        Assert.Contains("Still pending afterwards: 1 (1 security)", result.Summary);
        Assert.Same(Remaining, result.ScannedUpdates);
    }

    [Fact]
    public async Task Patch_RebootRequiredButPolicyForbids_DoesNotReboot()
    {
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.All, AllowReboot: true), new AgentPolicy(AllowReboot: false), new FakePatcher(), rebootRequired: true);

        Assert.Equal(JobOutcome.Succeeded, result.Outcome);
        Assert.False(result.RebootRequested);
        Assert.Contains("local policy forbids reboots", result.Summary);
    }

    [Fact]
    public async Task Patch_RebootRequiredButNotRequested_DoesNotReboot()
    {
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.All, AllowReboot: false), new AgentPolicy(), new FakePatcher(), rebootRequired: true);

        Assert.False(result.RebootRequested);
        Assert.Contains("not requested", result.Summary);
    }

    [Theory]
    [InlineData(false, PatchPermission.All, "allowAppUpdates")]
    [InlineData(true, PatchPermission.Security, "allowPatch")]
    public void AppUpdate_LocalPolicyVeto(bool allowAppUpdates, PatchPermission allowPatch, string hint)
    {
        var job = new AgentJob(Guid.NewGuid(), JobType.AppUpdate, PatchScope.All, false, Packages: ["7zip.7zip"]);

        var rejected = JobExecutor.CheckPolicy(job, new AgentPolicy(allowPatch, AllowAppUpdates: allowAppUpdates));

        Assert.Equal(JobOutcome.Rejected, rejected?.Outcome);
        Assert.Contains(hint, rejected!.Summary);
        Assert.Null(JobExecutor.CheckPolicy(job, new AgentPolicy()));
    }

    [Fact]
    public async Task Patch_AllUpdatesWithSecurityOnlyPolicy_IsRejectedWithoutTouchingSystem()
    {
        var patcher = new FakePatcher();
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.All, false), new AgentPolicy(PatchPermission.Security), patcher);

        Assert.Equal(JobOutcome.Rejected, result.Outcome);
        Assert.Equal(0, patcher.PatchCalls);
    }

    [Fact]
    public async Task Patch_PolicyNone_IsRejected()
    {
        var patcher = new FakePatcher();
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.Security, false), new AgentPolicy(PatchPermission.None), patcher);

        Assert.Equal(JobOutcome.Rejected, result.Outcome);
        Assert.Equal(0, patcher.PatchCalls);
    }

    [Fact]
    public async Task Patch_Failure_IsReportedAsFailed_WithoutReboot()
    {
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Patch, PatchScope.All, true), new AgentPolicy(), new FakePatcher(success: false), rebootRequired: true);

        Assert.Equal(JobOutcome.Failed, result.Outcome);
        Assert.False(result.RebootRequested);
    }

    [Fact]
    public async Task Reboot_RespectsPolicy()
    {
        var allowed = await Run(new AgentJob(Guid.NewGuid(), JobType.Reboot, PatchScope.Security, true), new AgentPolicy(), new FakePatcher());
        var forbidden = await Run(new AgentJob(Guid.NewGuid(), JobType.Reboot, PatchScope.Security, true), new AgentPolicy(AllowReboot: false), new FakePatcher());

        Assert.True(allowed.RebootRequested);
        Assert.Equal(JobOutcome.Rejected, forbidden.Outcome);
        Assert.False(forbidden.RebootRequested);
    }

    [Fact]
    public async Task Scan_ReturnsUpdates()
    {
        var result = await Run(new AgentJob(Guid.NewGuid(), JobType.Scan, PatchScope.Security, false), new AgentPolicy(), new FakePatcher(), updates: Remaining);

        Assert.Equal(JobOutcome.Succeeded, result.Outcome);
        Assert.Equal("1 updates available, 1 of them security.", result.Summary);
    }

    [Fact]
    public void PendingResult_DetectsWhetherRebootHappened()
    {
        var requested = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
        var pending = new PendingResult(Guid.NewGuid(), JobOutcome.Succeeded, "ok", requested);

        Assert.True(pending.HasRebooted(requested.AddMinutes(2)));   // gebootet nach dem Auslösen
        Assert.False(pending.HasRebooted(requested.AddDays(-3)));    // Bootzeit liegt davor: kein Neustart
    }

    [Fact]
    public void PendingResult_ForcesTheRebootWhenItDidNotHappen_AtMostTwice()
    {
        var requested = new DateTime(2026, 11, 13, 12, 0, 0, DateTimeKind.Utc);
        var oldBoot = requested.AddDays(-3);
        var pending = new PendingResult(Guid.NewGuid(), JobOutcome.Succeeded, "ok", requested);

        Assert.False(pending.ShouldForceReboot(oldBoot, requested.AddMinutes(2)));            // noch Zeit
        Assert.True(pending.ShouldForceReboot(oldBoot, requested.AddMinutes(3)));             // abgebrochen/blockiert: erzwingen
        Assert.False(pending.ShouldForceReboot(requested.AddMinutes(1), requested.AddMinutes(5))); // ist neu gestartet

        var once = pending with { ForceAttempts = 1, LastForcedAtUtc = requested.AddMinutes(6) };
        Assert.False(once.ShouldForceReboot(oldBoot, requested.AddMinutes(8)));  // 3 Minuten nach dem letzten Versuch
        Assert.True(once.ShouldForceReboot(oldBoot, requested.AddMinutes(9)));

        var twice = once with { ForceAttempts = 2 };
        Assert.False(twice.ShouldForceReboot(oldBoot, requested.AddMinutes(14))); // aufgeben, Fehler melden
    }

    [Fact]
    public void BootTime_InContainer_CountsFromTheContainerInit_NotTheHostKernel()
    {
        var now = new DateTime(2026, 12, 8, 18, 10, 0, DateTimeKind.Utc);
        var hostUptime = TimeSpan.FromDays(12);              // Proxmox-Node läuft seit 12 Tagen
        var containerInit = now.AddMinutes(-2);              // Container vor 2 Minuten neu gestartet

        Assert.Equal(containerInit, BootTime.Choose(now, hostUptime, containerInit));
        Assert.Equal(now - hostUptime, BootTime.Choose(now, hostUptime, null));            // /proc/1 nicht lesbar
        Assert.Equal(now - hostUptime, BootTime.Choose(now, hostUptime, now.AddHours(1))); // unplausibel: Zukunft

        // Der Fall von gitea: Neustart 1 Minute nach dem Auslösen wird erkannt, nichts wird erzwungen
        var pending = new PendingResult(Guid.NewGuid(), JobOutcome.Succeeded, "ok", now.AddMinutes(-3));
        Assert.True(pending.HasRebooted(BootTime.Choose(now, hostUptime, containerInit)));
        Assert.False(pending.ShouldForceReboot(BootTime.Choose(now, hostUptime, containerInit), now));
    }

    [Fact]
    public void AgentPolicy_MissingFile_UsesDefaults_AndFileOverrides()
    {
        var dir = Path.Combine(Path.GetTempPath(), "aiopatcher-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal(new AgentPolicy(PatchPermission.All, true), AgentPolicy.Load(dir));

            File.WriteAllText(Path.Combine(dir, AgentPolicy.FileName), """
                {
                  // nur Security, keine Neustarts
                  "allowPatch": "Security",
                  "allowReboot": false
                }
                """);
            Assert.Equal(new AgentPolicy(PatchPermission.Security, false), AgentPolicy.Load(dir));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
