using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Geplante Jobs, die kein Host abholt (Host war aus), verfallen nach der eingestellten Frist. Jobs mit Wartungsfenster
/// bleiben dem <see cref="AutoPatchScheduler"/> überlassen.
/// </summary>
public sealed class JobExpiryTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Site _site = new() { Name = "Homelab" };

    public JobExpiryTests()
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

    /// <summary>Ein eigener Host je Job: Jobs desselben Hosts stehen hintereinander an und verfallen anders (siehe unten).</summary>
    private PatchJob Job(string hostName, double createdHoursAgo, JobStatus status = JobStatus.Queued, DateTime? notAfter = null)
    {
        var host = new ManagedHost { Site = _site, Name = hostName, Hostname = hostName, CertificateThumbprint = hostName };
        _db.Hosts.Add(host);
        var job = new PatchJob
        {
            Host = host, Type = JobType.Patch, RequestedBy = "admin:test", Status = status,
            CreatedAt = Now.AddHours(-createdHoursAgo), NotAfter = notAfter,
            StartedAt = status == JobStatus.Running ? Now.AddHours(-createdHoursAgo) : null,
        };
        _db.Jobs.Add(job);
        return job;
    }

    /// <summary>Aufräumen mit der Frist aus den Einstellungen (0 = nie).</summary>
    private Task<int> Expire(int hours)
    {
        var schedule = new ScanSchedule();
        schedule.Use(new ScanSettingsRecord { JobExpiryHours = hours });
        return JobJanitor.ExpireQueuedAsync(_db, schedule.JobExpiry, Now, CancellationToken.None);
    }

    [Fact]
    public async Task QueuedLongerThanTheDeadline_IsCancelledWithReason()
    {
        var old = Job("nas01", 25);
        var fresh = Job("web01", 2);
        await _db.SaveChangesAsync();

        Assert.Equal(1, await Expire(24));

        Assert.Equal(JobStatus.Cancelled, old.Status);
        Assert.Equal(Now, old.FinishedAt);
        Assert.Contains("did not pick up the job within 24 hours", old.Summary);
        Assert.Equal(JobStatus.Queued, fresh.Status);

        var audit = await _db.AuditEntries.SingleAsync();
        Assert.Equal(("janitor", "job.expired", old.HostId), (audit.Actor, audit.Action, audit.HostId));
    }

    [Fact]
    public async Task MaintenanceWindowJobs_AndRunningOnes_AreLeftAlone()
    {
        var planned = Job("nas01", 25, notAfter: Now.AddHours(-20)); // Fensterende: Sache des Schedulers
        var running = Job("web01", 30, JobStatus.Running); // der Agent arbeitet daran
        await _db.SaveChangesAsync();

        Assert.Equal(0, await Expire(24));

        Assert.Equal(JobStatus.Queued, planned.Status);
        Assert.Equal(JobStatus.Running, running.Status);
    }

    [Fact]
    public async Task WaitingBehindAnotherJob_DoesNotExpire_AndTheDeadlineStartsOverAfterwards()
    {
        var running = Job("web01", 30, JobStatus.Running);
        var waiting = new PatchJob { Host = running.Host, Type = JobType.Reboot, RequestedBy = "admin:test", CreatedAt = Now.AddHours(-29) };
        _db.Jobs.Add(waiting);
        await _db.SaveChangesAsync();

        Assert.Equal(0, await Expire(24)); // der Host arbeitet noch am Job davor

        running.Status = JobStatus.Succeeded;
        running.FinishedAt = Now.AddHours(-1);
        await _db.SaveChangesAsync();
        Assert.Equal(0, await Expire(24)); // erst seit einer Stunde dran

        running.FinishedAt = Now.AddHours(-25);
        await _db.SaveChangesAsync();
        Assert.Equal(1, await Expire(24)); // seit 25 Stunden dran und nicht abgeholt
        Assert.Equal(JobStatus.Cancelled, waiting.Status);
    }

    [Fact]
    public async Task HostThatIsOff_LosesTheWholeQueue()
    {
        var first = Job("nas01", 30);
        _db.Jobs.Add(new PatchJob { Host = first.Host, Type = JobType.Reboot, RequestedBy = "admin:test", CreatedAt = Now.AddHours(-26) });
        // Zurückgezogen, nie gestartet: zählt nicht als Lebenszeichen des Hosts
        _db.Jobs.Add(new PatchJob { Host = first.Host, Type = JobType.Scan, RequestedBy = "admin:test", Status = JobStatus.Cancelled, CreatedAt = Now.AddHours(-26), FinishedAt = Now.AddHours(-1) });
        await _db.SaveChangesAsync();

        Assert.Equal(2, await Expire(24));
        Assert.DoesNotContain(await _db.Jobs.AsNoTracking().ToListAsync(), j => j.Status == JobStatus.Queued);
    }

    [Fact]
    public async Task WithoutADeadline_NothingExpires()
    {
        var job = Job("nas01", 500);
        await _db.SaveChangesAsync();

        Assert.Equal(0, await Expire(0)); // Einstellung "Nie"

        Assert.Equal(JobStatus.Queued, job.Status);
        Assert.False(await _db.AuditEntries.AnyAsync());
    }

    [Fact]
    public void Deadline_ComesFromTheSettings()
    {
        var schedule = new ScanSchedule();
        Assert.Equal(TimeSpan.FromHours(24), schedule.JobExpiry); // Standard

        schedule.Use(new ScanSettingsRecord { JobExpiryHours = 168 });
        Assert.Equal(TimeSpan.FromDays(7), schedule.JobExpiry);

        schedule.Use(new ScanSettingsRecord { JobExpiryHours = 0 });
        Assert.Null(schedule.JobExpiry);

        Assert.True(ScanSchedule.IsAllowedJobExpiryHours(0));
        Assert.False(ScanSchedule.IsAllowedJobExpiryHours(5));
    }
}
