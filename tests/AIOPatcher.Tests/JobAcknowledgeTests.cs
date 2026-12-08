using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Gescheiterte Jobs abhaken: Die Startseite mahnt sie dann nicht mehr an, in der Historie bleiben sie
/// unverändert stehen. Ohne das steht „11 Jobs sind gescheitert“ dort, bis die sieben Tage um sind.
/// </summary>
public sealed class JobAcknowledgeTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    // Echte Uhrzeit (auf Sekunden): FailedJobsAsync zählt die sieben Tage ab DateTime.UtcNow, ein festes Datum fiele irgendwann heraus
    private readonly DateTime _now = DateTime.UnixEpoch.AddSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    private Site _other = null!;

    public JobAcknowledgeTests()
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

    private ManagedHost Host(string name, Site? site = null)
    {
        var host = new ManagedHost
        {
            Site = site ?? new Site { Name = "Homelab" }, Name = name, Hostname = name, CertificateThumbprint = name, // je Host eigener Fingerabdruck
            CertificateExpiresAt = _now.AddYears(2), OsFamily = OsFamily.Linux,
        };
        _db.Hosts.Add(host);
        return host;
    }

    private PatchJob Job(ManagedHost host, JobStatus status, TimeSpan ago)
    {
        var job = new PatchJob
        {
            Host = host, HostId = host.Id, Type = JobType.Patch, RequestedBy = "admin:tester", Status = status,
            CreatedAt = _now - ago, FinishedAt = _now - ago, Summary = "apt-get exited with code 100.",
        };
        _db.Jobs.Add(job);
        return job;
    }

    [Fact]
    public async Task AcknowledgedJobs_DropOutOfTheTodo_ButStayInTheHistory()
    {
        var host = Host("pivpn");
        var failed = Job(host, JobStatus.Failed, TimeSpan.FromDays(4));
        var rejected = Job(host, JobStatus.Rejected, TimeSpan.FromDays(5));
        Job(host, JobStatus.Succeeded, TimeSpan.FromDays(1));
        Job(host, JobStatus.SucceededWithErrors, TimeSpan.FromDays(2)); // zählt nie mit: hält niemanden auf
        Job(host, JobStatus.Failed, TimeSpan.FromDays(30)); // außerhalb des Zeitraums
        await _db.SaveChangesAsync();

        Assert.Equal(2, (await HostEndpoints.FailedJobsAsync(_db, null, CancellationToken.None))!.Count);

        var acked = await JobEndpoints.AcknowledgeFailedAsync(_db, null, "admin:tester", _now, null, CancellationToken.None);

        Assert.Equal(2, acked);
        Assert.Null(await HostEndpoints.FailedJobsAsync(_db, null, CancellationToken.None)); // nichts mehr zu tun
        await _db.Entry(failed).ReloadAsync();
        await _db.Entry(rejected).ReloadAsync();
        Assert.Equal(JobStatus.Failed, failed.Status); // Status, Log und Ergebnis bleiben
        Assert.Equal("admin:tester", failed.AcknowledgedBy);
        Assert.Equal(_now, failed.AcknowledgedAt);
        Assert.NotNull(rejected.AcknowledgedAt);

        // Zweiter Klick hakt nichts mehr ab.
        Assert.Equal(0, await JobEndpoints.AcknowledgeFailedAsync(_db, null, "admin:tester", _now, null, CancellationToken.None));
    }

    [Fact]
    public async Task AcknowledgingOneSite_LeavesTheOthersAlone()
    {
        _other = new Site { Name = "Office" };
        var home = Host("pivpn");
        var office = Host("fileserver", _other);
        Job(home, JobStatus.Failed, TimeSpan.FromDays(1));
        Job(office, JobStatus.Failed, TimeSpan.FromDays(1));
        await _db.SaveChangesAsync();

        var acked = await JobEndpoints.AcknowledgeFailedAsync(_db, _other.Id, "admin:tester", _now, null, CancellationToken.None);

        Assert.Equal(1, acked);
        Assert.Null(await HostEndpoints.FailedJobsAsync(_db, _other.Id, CancellationToken.None));
        var home2 = await HostEndpoints.FailedJobsAsync(_db, home.SiteId, CancellationToken.None);
        Assert.Equal(1, home2!.Count); // die eigene Site mahnt weiter
        Assert.Equal(1, (await HostEndpoints.FailedJobsAsync(_db, null, CancellationToken.None))!.Count);
    }

    [Fact]
    public async Task OneFailedJob_PointsStraightToIt()
    {
        var host = Host("testserver");
        var job = Job(host, JobStatus.Failed, TimeSpan.FromDays(2));
        await _db.SaveChangesAsync();

        var todo = await HostEndpoints.FailedJobsAsync(_db, null, CancellationToken.None);

        Assert.Equal((1, 7, job.Id, "testserver"), (todo!.Count, todo.Days, todo.JobId, todo.HostName));
    }
}
