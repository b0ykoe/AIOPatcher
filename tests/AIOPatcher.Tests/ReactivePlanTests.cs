using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Notifications;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>Reaktive Patch-Pläne: Was löst aus, wann startet der Lauf, für wen, und vor allem wann nicht (noch einmal).</summary>
public sealed class ReactivePlanTests : IDisposable
{
    /// <summary>apt-Herkunft eines Updates, wie der Agent sie meldet.</summary>
    private const string Debian = "Debian-Security:12/stable-security";

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };
    private readonly ManagedHost _web1, _web2;
    private readonly Notifier _notifier = new();
    private readonly HashSet<ManagedHost> _offline = [];
    private DateTime _now = DateTime.UtcNow;

    public ReactivePlanTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _web1 = Host("web01");
        _web2 = Host("web02");
        _db.CveInfos.AddRange(
            new CveInfo { Id = "CVE-2026-1000", IsKev = true, Cvss = 9.8, Epss = 0.9 },
            new CveInfo { Id = "CVE-2026-2000", IsKev = true, KevRansomware = true, Cvss = 7.5 },
            new CveInfo { Id = "CVE-2026-3000", Cvss = 9.1, Epss = 0.02 },
            new CveInfo { Id = "CVE-2026-4000", Cvss = 5.0, Epss = 0.57 });
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // --- Auslösen ----------------------------------------------------------------------------------

    [Fact]
    public async Task ExploitedCve_StartsARun_OnlyForTheAffectedHost()
    {
        var plan = Plan(new PlanTrigger(PlanTriggerKind.Kev));
        Update(_web1, "libssl3", "CVE-2026-1000", source: "openssl");
        Update(_web2, "nano", "CVE-2026-4000");

        await Tick();
        Assert.Empty(_db.RunbookRuns); // sammelt erst noch
        Assert.Contains("starting shortly", (await Reload(plan)).LastWindowNote);

        await Tick(minutes: 6);
        await Tick();
        var run = await _db.RunbookRuns.Include(r => r.Items).SingleAsync();
        Assert.Equal(ReactivePlans.Actor, run.RequestedBy);
        Assert.Equal("CVE-2026-1000 (actively exploited) in openssl: web01", run.TriggerReason);
        Assert.Equal("web01", Assert.Single(run.Items).HostName);
        Assert.Null(run.NotAfter);
        var job = await _db.Jobs.SingleAsync();
        Assert.Equal((JobType.Patch, _web1.Id), (job.Type, job.HostId));
        Assert.Contains(Drain(), n => n.Event == NotificationEvents.RunTriggered && n.Message.Contains("CVE-2026-1000"));
        Assert.Contains(_db.AuditEntries, a => a.Action == "runbook.triggered");
        Assert.Null((await Reload(plan)).LastWindowNote);
    }

    [Fact]
    public async Task TheSameEvent_FiresOnlyOnce_EvenIfThePatchDidNotHelp()
    {
        Plan(new PlanTrigger(PlanTriggerKind.Kev), new PlanTrigger(PlanTriggerKind.Cvss, 9));
        Update(_web1, "openssl", "CVE-2026-1000");
        await Fire();
        await FinishJobs();
        await Tick(minutes: 1);
        Assert.Equal(RunStatus.Succeeded, (await _db.RunbookRuns.SingleAsync()).Status);

        // Das Update steht nach dem Lauf immer noch an, auch nach der CVE-Lücke im nächsten Scan
        var update = await _db.PendingUpdates.SingleAsync();
        update.Cves = null;
        await Tick(minutes: 60);
        update.Cves = "CVE-2026-1000";
        for (var day = 0; day < 4; day++)
        {
            await Tick(minutes: 24 * 60);
        }

        Assert.Single(_db.RunbookRuns);
    }

    [Fact]
    public async Task ANewCve_WaitsForTheCooldown_ThenFiresAgain()
    {
        var plan = Plan(new PlanTrigger(PlanTriggerKind.Cvss, 9));
        Update(_web1, "openssl", "CVE-2026-1000");
        await Fire();
        await FinishJobs();
        await Tick(minutes: 1);

        Update(_web1, "sudo", "CVE-2026-3000");
        await Tick(minutes: 30);
        await Tick(minutes: 30);
        Assert.Single(_db.RunbookRuns);
        Assert.Contains("patched only recently: web01", (await Reload(plan)).LastWindowNote);

        await Tick(minutes: 12 * 60);
        Assert.Equal(2, await _db.RunbookRuns.CountAsync());
        Assert.Contains(_db.RunbookRuns, r => r.TriggerReason == "CVE-2026-3000 (CVSS 9.1) in sudo: web01");
    }

    [Fact]
    public async Task HostsReportingOneAfterAnother_EndUpInOneRun()
    {
        Plan(new PlanTrigger(PlanTriggerKind.Kev));
        Update(_web1, "openssl", "CVE-2026-1000");
        await Tick();
        await Tick(minutes: 4);
        Update(_web2, "openssl", "CVE-2026-1000");
        await Tick(minutes: 2); // neues Ereignis: wieder kurz warten
        Assert.Empty(_db.RunbookRuns);
        await Tick(minutes: 6);
        Assert.Equal("CVE-2026-1000 (actively exploited) in openssl: web01, web02", (await _db.RunbookRuns.SingleAsync()).TriggerReason);
        Assert.Equal(2, await _db.RunbookRunItems.CountAsync());
    }

    [Fact]
    public async Task Delay_HoldsTheRunBack()
    {
        var plan = Plan(p => p.TriggerDelayHours = 48, new PlanTrigger(PlanTriggerKind.SecurityUpdate));
        Update(_web1, "openssl");
        await Fire();
        await Tick(minutes: 47 * 60);
        Assert.Empty(_db.RunbookRuns);
        Assert.Contains("48 h", (await Reload(plan)).LastWindowNote);
        await Tick(minutes: 60);
        Assert.Single(_db.RunbookRuns);
    }

    [Fact]
    public async Task Window_IsRespected()
    {
        _now = new DateTime(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc); // 13:00 Berlin
        var plan = Plan(p => (p.ScheduleEnabled, p.ScheduleDays, p.ScheduleStart, p.ScheduleDurationMinutes) = (true, MaintenanceDays.Daily, new TimeOnly(3, 0), 120),
            new PlanTrigger(PlanTriggerKind.Kev));
        Update(_web1, "openssl", "CVE-2026-1000");
        await Fire();
        Assert.Empty(_db.RunbookRuns);
        Assert.Contains("waiting for the time window", (await Reload(plan)).LastWindowNote);

        _now = new DateTime(2026, 12, 15, 2, 30, 0, DateTimeKind.Utc); // 03:30 Berlin
        await Tick();
        await Tick();
        var run = await _db.RunbookRuns.SingleAsync();
        Assert.Equal(new DateTime(2026, 12, 15, 4, 0, 0, DateTimeKind.Utc), run.NotAfter);
        Assert.Equal(run.NotAfter, (await _db.Jobs.SingleAsync()).NotAfter);
    }

    [Fact]
    public async Task WindowOver_BeforeTheHostStarted_FiresAgainInTheNextWindow()
    {
        _now = new DateTime(2026, 12, 15, 2, 30, 0, DateTimeKind.Utc);
        Plan(p =>
        {
            (p.ScheduleEnabled, p.ScheduleDays, p.ScheduleStart, p.ScheduleDurationMinutes) = (true, MaintenanceDays.Daily, new TimeOnly(3, 0), 120);
            p.FailurePolicy = RunbookFailurePolicy.ContinueAndReport;
            p.TriggerCooldownHours = 72;
        }, new PlanTrigger(PlanTriggerKind.Kev));
        Update(_web1, "openssl", "CVE-2026-1000");
        await Fire();
        var job = await _db.Jobs.SingleAsync();

        _now = new DateTime(2026, 12, 15, 4, 1, 0, DateTimeKind.Utc);
        (job.Status, job.FinishedAt) = (JobStatus.Cancelled, _now);
        await Tick();
        Assert.Equal(RunStatus.Failed, (await _db.RunbookRuns.SingleAsync()).Status);

        _now = new DateTime(2026, 12, 16, 2, 30, 0, DateTimeKind.Utc);
        await Tick();
        Assert.Equal(2, await _db.RunbookRuns.CountAsync()); // trotz 72 Std. Abstand: gepatcht wurde ja nichts
    }

    [Fact]
    public async Task LaterGroup_NotReachedInTheWindow_EndsTheRunInsteadOfPausing()
    {
        _now = new DateTime(2026, 12, 15, 2, 30, 0, DateTimeKind.Utc);
        var plan = Plan(p => (p.ScheduleEnabled, p.ScheduleDays, p.ScheduleStart, p.ScheduleDurationMinutes) = (true, MaintenanceDays.Daily, new TimeOnly(3, 0), 120),
            new PlanTrigger(PlanTriggerKind.Kev));
        plan.Waves[0].IncludeOthers = false;
        plan.Waves[0].Hosts.Add(new RunbookWaveHost { HostId = _web1.Id });
        _db.RunbookWaves.Add(new RunbookWave { RunbookId = plan.Id, Order = 2, Name = "Later", Hosts = [new RunbookWaveHost { HostId = _web2.Id }] });
        Update(_web1, "openssl", "CVE-2026-1000");
        Update(_web2, "openssl", "CVE-2026-1000");
        await Fire();
        Assert.Single(_db.Jobs);

        _now = new DateTime(2026, 12, 15, 4, 1, 0, DateTimeKind.Utc);
        await FinishJobs();
        await Tick(minutes: 1);
        await Tick(minutes: 1);
        var run = await _db.RunbookRuns.Include(r => r.Items).SingleAsync();
        Assert.False(RunbookEngine.IsActive(run.Status));
        Assert.Equal(RunItemStatus.Skipped, run.Items.Single(i => i.HostName == "web02").Status);

        _db.PendingUpdates.RemoveRange(_db.PendingUpdates.Where(u => u.HostId == _web1.Id));
        _now = new DateTime(2026, 12, 16, 2, 30, 0, DateTimeKind.Utc);
        await Tick();
        var second = await _db.RunbookRuns.Include(r => r.Items).OrderByDescending(r => r.CreatedAt).FirstAsync();
        Assert.Equal("web02", Assert.Single(second.Items).HostName);
    }

    [Fact]
    public async Task OfflineHosts_Wait_WithoutHoldingUpTheOthers()
    {
        var plan = Plan(new PlanTrigger(PlanTriggerKind.Kev));
        Update(_web1, "openssl", "CVE-2026-1000");
        Update(_web2, "openssl", "CVE-2026-1000");
        _offline.Add(_web2);
        _web2.LastSeenAt = _now.AddHours(-3);
        await Fire();
        Assert.Equal("web01", (await _db.RunbookRunItems.SingleAsync()).HostName);
        await FinishJobs();
        await Tick(minutes: 1);
        await Tick(minutes: 1);
        Assert.Contains("offline: web02", (await Reload(plan)).LastWindowNote);
        Assert.Single(_db.RunbookRuns);

        _offline.Clear();
        await Tick(minutes: 1);
        Assert.Equal(["web01", "web02"], await _db.RunbookRunItems.OrderBy(i => i.HostName).Select(i => i.HostName).ToListAsync());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task PatchFreeze_HoldsThePlan_UnlessItIsMeantForEmergencies(bool ignoreFreezes, int runs)
    {
        var plan = Plan(p => p.IgnoreFreezes = ignoreFreezes, new PlanTrigger(PlanTriggerKind.Kev));
        _db.PatchFreezes.Add(new PatchFreeze { Name = "Holidays", StartsAt = _now.AddDays(-1), EndsAt = _now.AddDays(10), CreatedBy = "admin" });
        Update(_web1, "openssl", "CVE-2026-1000");
        await Fire();
        Assert.Equal(runs, await _db.RunbookRuns.CountAsync());
        Assert.Equal(runs, await _db.Jobs.CountAsync());
        Assert.Equal(!ignoreFreezes, (await Reload(plan)).LastWindowNote?.Contains("Holidays") == true);
    }

    [Fact]
    public async Task DisabledPatchJobs_KeepTheEventOpen()
    {
        var plan = Plan(new PlanTrigger(PlanTriggerKind.Kev));
        Update(_web1, "openssl", "CVE-2026-1000");
        var features = new FeatureFlags(new AIOPatcherOptions());
        await features.SetAsync(_db, Feature.PatchJobs, false, "admin", default);
        await Tick(features: features);
        await Tick(minutes: 10, features: features);
        Assert.Empty(_db.RunbookRuns);
        Assert.Contains("turned off", (await Reload(plan)).LastWindowNote);

        await features.SetAsync(_db, Feature.PatchJobs, true, "admin", default);
        await Tick(minutes: 1, features: features);
        Assert.Single(_db.RunbookRuns);
    }

    // --- Was passt? --------------------------------------------------------------------------------

    [Theory]
    [InlineData(PlanTriggerKind.Kev, null, null, "CVE-2026-1000 (actively exploited) in openssl", "CVE-2026-2000 (actively exploited) in linux")]
    [InlineData(PlanTriggerKind.Ransomware, null, null, "CVE-2026-2000 (Ransomware) in linux")]
    [InlineData(PlanTriggerKind.Cvss, 9.0, null, "CVE-2026-1000 (CVSS 9.8) in openssl", "CVE-2026-3000 (CVSS 9.1) in sudo")]
    [InlineData(PlanTriggerKind.Epss, 57.0, null, "CVE-2026-1000 (EPSS 90 %) in openssl", "CVE-2026-4000 (EPSS 57 %) in nano")]
    [InlineData(PlanTriggerKind.SecurityUpdate, null, null, "security update libssl3 2.0", "security update linux-image 2.0", "security update sudo 2.0")]
    [InlineData(PlanTriggerKind.Package, null, "openssl, nan?", "update libssl3 2.0", "update nano 2.0")]
    [InlineData(PlanTriggerKind.SecurityCount, 3.0, null, "at least 3 security updates open")]
    [InlineData(PlanTriggerKind.SecurityCount, 4.0, null)]
    [InlineData(PlanTriggerKind.UpdateAge, 14.0, null, "updates open for at least 14 days")]
    [InlineData(PlanTriggerKind.UpdateAge, 40.0, null)]
    [InlineData(PlanTriggerKind.RebootRequired, null, null, "reboot pending")]
    public async Task Triggers_MatchWhatTheyPromise(PlanTriggerKind kind, double? value, string? pattern, params string[] expected)
    {
        var plan = Plan(p => p.Waves[0].AllowReboot = true, new PlanTrigger(kind, value, pattern));
        Update(_web1, "libssl3", "CVE-2026-1000", source: "openssl");
        Update(_web1, "linux-image", "CVE-2026-2000", source: "linux");
        Update(_web1, "sudo", "CVE-2026-3000").FirstSeenAt = _now.AddDays(-20);
        Update(_web1, "nano", "CVE-2026-4000", security: false);
        _web1.RebootRequired = true;
        await _db.SaveChangesAsync();

        var matches = await ReactivePlans.MatchAsync(_db, plan, _now, default);
        Assert.Equal(expected.Order(), matches.Select(m => m.Detail).Order());
        Assert.All(matches, m => Assert.Equal(_web1.Id, m.HostId));
    }

    [Fact]
    public async Task OnlyWhatTheRunCouldFix_Triggers()
    {
        var plan = Plan(p => p.Waves[0].Scope = PatchScope.Security, new PlanTrigger(PlanTriggerKind.Cvss, 5), new PlanTrigger(PlanTriggerKind.RebootRequired));
        Update(_web1, "nano", "CVE-2026-4000", security: false);                   // nicht im Umfang der Gruppe
        Update(_web1, "sudo", "CVE-2026-3000");                                    // zurückgehalten
        Update(_web2, "openssl", "CVE-2026-1000");                                 // hingenommen, aber nur auf web01
        Update(_web1, "openssl", "CVE-2026-1000");
        Update(_web2, "tar", "CVE-2026-3000", source: "tar", origin: Debian);      // Debian: unwichtig
        Update(_web2, "bash", "CVE-2026-2000", source: "bash", origin: Debian);    // ebenso, wird aber ausgenutzt
        _db.PackageHolds.Add(new PackageHold { Pattern = "sudo", SiteId = _site.Id, CreatedBy = "admin" });
        _db.VulnerabilityAcks.Add(new VulnerabilityAck { CveId = "CVE-2026-1000", HostId = _web1.Id, CreatedBy = "admin", CreatedAt = _now });
        _db.DebianUrgencies.AddRange(new DebianCveUrgency { Source = "tar", CveId = "CVE-2026-3000", Urgency = "unimportant" },
            new DebianCveUrgency { Source = "bash", CveId = "CVE-2026-2000", Urgency = "unimportant" });
        _web1.RebootRequired = true;                                               // Gruppe darf nicht neu starten
        await _db.SaveChangesAsync();

        var matches = await ReactivePlans.MatchAsync(_db, plan, _now, default);
        Assert.Equal(["CVE-2026-1000 (CVSS 9.8) in openssl", "CVE-2026-2000 (CVSS 7.5) in bash"], matches.Select(m => m.Detail).Order());
        Assert.All(matches, m => Assert.Equal(_web2.Id, m.HostId));
    }

    /// <summary>Was Debian für unwichtig hält, gilt nicht für das gleichnamige Paket, das Ubuntu selbst gebaut hat.</summary>
    [Theory]
    [InlineData("Debian:12.8/stable, Debian-Security:12/stable-security", false)]
    [InlineData("Debian-Security:12/stable-security", false)]
    [InlineData("Ubuntu:24.04/noble-updates, Ubuntu:24.04/noble-security", true)]
    [InlineData(null, true)]
    public async Task DebianRating_StopsThePlan_OnlyForUpdatesFromDebian(string? origin, bool starts)
    {
        var plan = Plan(new PlanTrigger(PlanTriggerKind.Cvss, 9), new PlanTrigger(PlanTriggerKind.Epss, 1));
        Update(_web1, "tar", "CVE-2026-3000", source: "tar", origin: origin);
        _db.DebianUrgencies.Add(new DebianCveUrgency { Source = "tar", CveId = "CVE-2026-3000", Urgency = "unimportant" });
        await _db.SaveChangesAsync();

        var matches = await ReactivePlans.MatchAsync(_db, plan, _now, default);
        Assert.Equal(starts ? [PlanTriggerKind.Cvss, PlanTriggerKind.Epss] : [], matches.Select(m => m.Kind));
    }

    [Fact]
    public async Task MissedWindow_IsCaughtUp_WhenTheHostIsBack()
    {
        Plan(new PlanTrigger(PlanTriggerKind.MissedWindow));
        Update(_web1, "openssl");
        _db.Jobs.Add(new PatchJob
        {
            HostId = _web1.Id, Type = JobType.Patch, Scope = PatchScope.Security, RequestedBy = "runbook:Patchday", Status = JobStatus.Cancelled,
            CreatedAt = _now.AddHours(-10), NotAfter = _now.AddHours(-6), FinishedAt = _now.AddHours(-6),
        });
        _offline.Add(_web1);
        _web1.LastSeenAt = _now.AddHours(-20);
        await Fire();
        Assert.Empty(_db.RunbookRuns);

        _offline.Clear();
        await Tick(minutes: 1);
        Assert.Equal("maintenance window missed: web01", (await _db.RunbookRuns.SingleAsync()).TriggerReason);
        await FinishJobs();
        await Tick(minutes: 1);
        await Tick(minutes: 24 * 60);
        Assert.Single(_db.RunbookRuns);
    }

    [Fact]
    public async Task RebootPending_FiresAgain_AfterItWasGone()
    {
        Plan(p => p.Waves[0].AllowReboot = true, new PlanTrigger(PlanTriggerKind.RebootRequired));
        _web1.RebootRequired = true;
        await Fire();
        _web1.RebootRequired = false;
        await FinishJobs();
        await Tick(minutes: 1);
        await Tick(minutes: 120);
        Assert.Empty(_db.RunbookTriggerHits);

        _web1.RebootRequired = true;
        await Tick(minutes: 24 * 60);
        await Tick(minutes: 6);
        Assert.Equal(2, await _db.RunbookRuns.CountAsync());
    }

    // --- Speichern, Spuren ---------------------------------------------------------------------------

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task Saving_TreatsWhatIsAlreadyOpen_AsKnown_UnlessAskedOtherwise(bool triggerExisting, int runs)
    {
        Update(_web1, "openssl", "CVE-2026-1000");
        await _db.SaveChangesAsync();
        var created = Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await Create(Request(existing: triggerExisting)));
        Assert.Equal(runs, created.Value!.Reaction!.WaitingHosts);
        await Fire();
        Assert.Equal(runs, await _db.RunbookRuns.CountAsync());

        Update(_web2, "openssl", "CVE-2026-1000"); // auf einem weiteren Host ist es neu
        if (runs > 0)
        {
            await FinishJobs();
            await Tick(minutes: 1);
        }

        await Fire();
        Assert.Equal(runs + 1, await _db.RunbookRuns.CountAsync());
    }

    [Fact]
    public async Task SavingAgain_WithExisting_ReleasesTheKnownOnes_AndDisarmingForgetsThem()
    {
        Update(_web1, "openssl", "CVE-2026-1000");
        await _db.SaveChangesAsync();
        var id = Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await Create(Request())).Value!.Id;
        Assert.NotNull((await _db.RunbookTriggerHits.SingleAsync()).HandledAt);

        Assert.IsType<Ok<RunbookEndpoints.RunbookDto>>(await Save(id, Request()));
        Assert.NotNull((await _db.RunbookTriggerHits.SingleAsync()).HandledAt);
        Assert.IsType<Ok<RunbookEndpoints.RunbookDto>>(await Save(id, Request(existing: true)));
        Assert.Null((await _db.RunbookTriggerHits.SingleAsync()).HandledAt);

        Assert.IsType<Ok<RunbookEndpoints.RunbookDto>>(await Save(id, Request() with { TriggersEnabled = false }));
        Assert.Empty(_db.RunbookTriggerHits);
        await Fire();
        Assert.Empty(_db.RunbookRuns);
    }

    [Fact]
    public async Task ReactivePlan_TakesNoHost_FromTheNormalPlan()
    {
        var pve = Host("pve");
        pve.PlanExcluded = true;
        var patchday = new Runbook { Name = "Patchday", Waves = [new RunbookWave { Order = 1, Name = "All", IncludeOthers = true, Hosts = [new RunbookWaveHost { Host = _web1 }] }] };
        _db.Runbooks.Add(patchday);
        await _db.SaveChangesAsync();

        // "Alle übrigen" darf ein reaktiver Plan zusätzlich haben, und web01 bleibt im Patchday ausgewählt
        var request = Request() with { Waves = [new("Everything", PatchScope.Security, false, false, [_web1.Id, pve.Id], IncludeOthers: true)] };
        var created = Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await Create(request)).Value!;
        Assert.Equal(["pve", "web01", "web02"], created.Waves[0].Members!.Select(m => m.Name));

        _db.ChangeTracker.Clear();
        var normal = await PatchPlans.ResolveAsync(_db, default);
        Assert.Equal(patchday.Id, normal[_web1.Id].PlanId);
        Assert.Equal(PlanVia.Host, normal[_web1.Id].Via);
        Assert.Equal(patchday.Id, normal[_web2.Id].PlanId);
        Assert.False(normal.ContainsKey(pve.Id)); // bleibt aus dem normalen Patchday heraus
        Assert.True((await _db.Hosts.SingleAsync(h => h.Id == pve.Id)).PlanExcluded);
        Assert.Equal("Emergency", Assert.Single(await HostEndpoints.OtherPlansAsync(_db, pve.Id, default)).Name);
        Assert.Equal("Emergency", Assert.Single(await HostEndpoints.OtherPlansAsync(_db, _web1.Id, default)).Name);
    }

    [Fact]
    public async Task AssigningAHost_ToAnotherNormalPlan_KeepsItInTheReactiveOne()
    {
        var created = Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await Create(Request() with
        {
            Waves = [new("Chosen", PatchScope.Security, false, false, [_web1.Id])],
        })).Value!;
        var patchday = new Runbook { Name = "Patchday", Waves = [new RunbookWave { Order = 1, Name = "All" }] };
        _db.Runbooks.Add(patchday);
        await _db.SaveChangesAsync();

        await HostEndpoints.AssignPlanAsync([_web1.Id], patchday.Id, null, _db, Audit, default);
        Assert.Equal(2, await _db.RunbookWaveHosts.CountAsync(m => m.HostId == _web1.Id));
        await HostEndpoints.AssignPlanAsync([_web1.Id], null, null, _db, Audit, default);
        Assert.Empty(_db.RunbookWaveHosts);
        Assert.NotEqual(Guid.Empty, created.Id);
    }

    [Fact]
    public async Task Validation_NamesTheProblem()
    {
        await Rejects(Request() with { Triggers = [] }, "triggers");
        await Rejects(Request() with { Triggers = [new(PlanTriggerKind.Cvss)] }, "triggers");
        await Rejects(Request() with { Triggers = [new(PlanTriggerKind.Cvss, 11)] }, "triggers");
        await Rejects(Request() with { Triggers = [new(PlanTriggerKind.Kev), new(PlanTriggerKind.Kev)] }, "triggers");
        await Rejects(Request() with { Triggers = [new(PlanTriggerKind.NewImage)] }, "triggers");
        await Rejects(Request() with { Triggers = [new(PlanTriggerKind.Package, Pattern: "*")] }, "triggers");
        await Rejects(Request() with { Triggers = [new(PlanTriggerKind.RebootRequired)] }, "triggers");
        await Rejects(Request() with { TriggerCooldownHours = 0 }, "triggerCooldownHours");
        await Rejects(Request() with { TriggerDelayHours = 1000 }, "triggerDelayHours");
        await Rejects(Request() with { ScheduleEnabled = true, ScheduleDays = 0 }, "scheduleDays");
        Assert.Empty(_db.Runbooks);
        Assert.IsType<Created<RunbookEndpoints.RunbookDto>>(await Create(Request()));

        async Task Rejects(RunbookEndpoints.RunbookRequest request, string field)
        {
            var problem = Assert.IsType<ProblemHttpResult>(await Create(request));
            Assert.Contains(field, Assert.IsType<HttpValidationProblemDetails>(problem.ProblemDetails).Errors.Keys);
            _db.ChangeTracker.Clear();
        }
    }

    [Fact]
    public async Task Preview_ListsAffectedHosts_WithoutSaving()
    {
        Update(_web1, "openssl", "CVE-2026-1000");
        await _db.SaveChangesAsync();
        var preview = Assert.IsType<Ok<RunbookEndpoints.TriggerPreviewDto>>(await RunbookEndpoints.PreviewTriggers(Request(), _db, default)).Value!;
        var host = Assert.Single(preview.Hosts);
        Assert.Equal("web01", host.Name);
        Assert.Equal("CVE-2026-1000 (actively exploited) in openssl", Assert.Single(host.Details));
        Assert.Empty(_db.Runbooks);
        Assert.Empty(_db.RunbookTriggerHits);
    }

    [Fact]
    public void Triggers_SurviveStorage_AndBrokenTextIsNoTrigger()
    {
        List<PlanTrigger> triggers = [new(PlanTriggerKind.Cvss, 9.5), new(PlanTriggerKind.Package, Pattern: "openssh*")];
        Assert.Equal(triggers, ReactivePlans.Parse(ReactivePlans.Serialize(triggers)));
        Assert.Empty(ReactivePlans.Parse("[{\"kind\":\"FromTheFuture\"}]"));
        Assert.Empty(ReactivePlans.Parse(null));
    }

    // --- Hilfen --------------------------------------------------------------------------------------

    private AuditLog Audit => new(_db, new HttpContextAccessor());

    private Task<IResult> Create(RunbookEndpoints.RunbookRequest request) =>
        RunbookEndpoints.CreateRunbook(request, _db, new ServerClock(new AIOPatcherOptions()), Audit, default);

    private Task<IResult> Save(Guid id, RunbookEndpoints.RunbookRequest request) =>
        RunbookEndpoints.UpdateRunbook(id, request, _db, new ServerClock(new AIOPatcherOptions()), Audit, default);

    private static RunbookEndpoints.RunbookRequest Request(bool existing = false) =>
        new("Emergency", null, RunbookFailurePolicy.ContinueAndReport, false, 0, "03:00", 120,
            [new("All", PatchScope.Security, false, false, [], IncludeOthers: true)],
            Reactive: true, TriggersEnabled: true, Triggers: [new PlanTrigger(PlanTriggerKind.Kev)], TriggerExisting: existing);

    private ManagedHost Host(string name)
    {
        var host = new ManagedHost { Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = _now, LastScanAt = _now, OsFamily = OsFamily.Linux };
        _db.Hosts.Add(host);
        return host;
    }

    private PendingUpdate Update(ManagedHost host, string name, string? cves = null, string? source = null, bool security = true, string? origin = null)
    {
        var update = new PendingUpdate
        {
            HostId = host.Id, Name = name, AvailableVersion = "2.0", IsSecurity = security, Cves = cves, SourcePackage = source, Classification = origin, FirstSeenAt = _now,
        };
        _db.PendingUpdates.Add(update);
        return update;
    }

    private Runbook Plan(params PlanTrigger[] triggers) => Plan(_ => { }, triggers);

    private Runbook Plan(Action<Runbook> configure, params PlanTrigger[] triggers)
    {
        var plan = new Runbook
        {
            Name = "Emergency", Reactive = true, TriggersEnabled = true, Triggers = ReactivePlans.Serialize(triggers),
            Waves = [new RunbookWave { Order = 1, Name = "All", Scope = PatchScope.All, IncludeOthers = true }],
        };
        configure(plan);
        _db.Runbooks.Add(plan);
        _db.SaveChanges();
        return plan;
    }

    private async Task<Runbook> Reload(Runbook plan) => await _db.Runbooks.AsNoTracking().SingleAsync(r => r.Id == plan.Id);

    private async Task Tick(int minutes = 0, FeatureFlags? features = null)
    {
        _now = _now.AddMinutes(minutes);
        foreach (var host in _db.Hosts.Local.Where(h => !_offline.Contains(h)))
        {
            host.LastSeenAt = _now;
            host.LastScanAt = _now;
        }

        await _db.SaveChangesAsync();
        await RunbookEngine.TickAsync(_db, Berlin, _now, default, _notifier, triggers: new TriggerCheck(TimeSpan.FromMinutes(10), features));
    }

    /// <summary>Ereignis wahrnehmen und das kurze Sammeln abwarten; der Takt nach dem Start legt die Jobs an.</summary>
    private async Task Fire()
    {
        await Tick();
        await Tick(minutes: 6);
        await Tick();
    }

    private async Task FinishJobs()
    {
        foreach (var job in await _db.Jobs.Where(j => j.Status == JobStatus.Queued).ToListAsync())
        {
            (job.Status, job.StartedAt, job.FinishedAt) = (JobStatus.Succeeded, _now, _now);
        }

        await _db.SaveChangesAsync();
    }

    private List<Notification> Drain()
    {
        var list = new List<Notification>();
        while (_notifier.Reader.TryRead(out var n))
        {
            list.Add(n);
        }

        return list;
    }
}
