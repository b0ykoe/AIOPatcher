using System.Runtime.Versioning;
using AIOPatcher.Agent.Platforms.Windows;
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
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

/// <summary>
/// Gescheiterte Updates: Der Agent übersetzt den Fehlercode, der Server merkt sich den Fehlschlag am Job und das
/// Dashboard bekommt ihn mit Code und Grund (statt nur „nicht installiert“).
/// </summary>
public sealed class WindowsUpdateFailureTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly FeatureFlags _features = new(new AIOPatcherOptions());
    private readonly AgentDownloads _downloads = new(new AIOPatcherOptions { DataDirectory = Path.Combine(Path.GetTempPath(), "aiopatcher-tests", Guid.NewGuid().ToString("N")) });
    private readonly Notifier _notifier = new();
    private readonly ManagedHost _host;

    public WindowsUpdateFailureTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _host = new ManagedHost
        {
            Site = new Site { Name = "Home" }, Name = "win1", Hostname = "win1", CertificateThumbprint = "x",
            CertificateExpiresAt = DateTime.UtcNow.AddYears(2), OsFamily = OsFamily.Windows,
        };
        _db.Hosts.Add(_host);
        _db.SaveChanges();
        _features.LoadAsync(_db, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>Verschickte Benachrichtigungen abholen.</summary>
    private List<Notification> Drain()
    {
        var list = new List<Notification>();
        while (_notifier.Reader.TryRead(out var n))
        {
            list.Add(n);
        }

        return list;
    }

    /// <summary>Antwort des Agents auf den Auftrag, der zu diesem Job gehört (denselben Weg nimmt der echte Agent).</summary>
    private async Task AnswerAsync(PatchJob job, JobOutcome outcome, string summary, IReadOnlyList<UpdateFailure>? failures)
    {
        var task = new AgentTaskRecord
        {
            HostId = _host.Id, Module = AgentModules.Updates, Action = ModuleActions.Install, JobId = job.Id, Status = JobStatus.Running,
        };
        _db.AgentTasks.Add(task);
        await _db.SaveChangesAsync();

        var (status, _) = await PullEndpoints.ApplyResultAsync(_db, new AuditLog(_db, new HttpContextAccessor()), _notifier, _features, _downloads, null,
            _host, task.Id, new TaskResultRequest(outcome, summary, FailedUpdates: failures), NullLogger.Instance, CancellationToken.None);
        Assert.Equal(200, status);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void Describe_ExplainsTheServicingCodes_AndStaysSilentOnUnknownOnes()
    {
        Assert.Contains("component store", WindowsUpdateApi.Describe(unchecked((int)0x800F0991)));
        Assert.Contains("component store", WindowsUpdateApi.Describe(unchecked((int)0x800F0984)));
        Assert.NotNull(WindowsUpdateApi.Describe(unchecked((int)0x80070005)));
        Assert.Null(WindowsUpdateApi.Describe(unchecked((int)0x8badf00d)));
    }

    [Fact]
    public async Task FailedUpdate_IsKeptOnTheJob_AndReportedWithCodeAndReason()
    {
        var update = new PendingUpdate { HostId = _host.Id, Name = "2026-11 Cumulative Update (KB5050009)", AvailableVersion = "KB5050009", IsSecurity = true };
        _db.PendingUpdates.Add(update);
        var job = new PatchJob
        {
            HostId = _host.Id, Type = JobType.Patch, Scope = PatchScope.Security, RequestedBy = "admin:tester", Status = JobStatus.Running,
            UpdatesSnapshot = await ChangelogEndpoints.SnapshotAsync(_db, _host.Id, PatchScope.All, CancellationToken.None),
        };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        // Der Agent meldet den Fehlschlag mit HRESULT; dazu ein Update, das beim Start noch nicht anstand.
        await AnswerAsync(job, JobOutcome.Failed, "0 of 1 update(s) installed, 1 failed: KB5050009 0x800F0991.",
            [
                new UpdateFailure("2026-11 Cumulative Update (KB5050009)", "KB5050009", "0x800F0991", "Windows cannot apply the update"),
                new UpdateFailure(".NET 8 Update (KB5050111)", "KB5050111", "0x80070643", "The installer of the update failed"),
            ]);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.NotNull(job.FailedUpdates);

        var result = await ChangelogEndpoints.JobUpdatesAsync(job.Id, _db, CancellationToken.None);
        var rows = Assert.IsType<Ok<List<ChangelogEndpoints.JobUpdateDto>>>(result).Value!;

        var cumulative = rows.Single(r => r.Name.StartsWith("2026-11"));
        Assert.Equal("failed", cumulative.State);
        Assert.Equal("0x800F0991", cumulative.Code);
        Assert.Equal("KB5050009", cumulative.Package);
        Assert.Equal("Windows cannot apply the update", cumulative.Reason);

        // Nicht im Schnappschuss, aber gemeldet: hängt hinten dran, damit der Grund nicht verloren geht.
        var dotnet = rows.Single(r => r.Name.StartsWith(".NET"));
        Assert.Equal("failed", dotnet.State);
        Assert.Equal("0x80070643", dotnet.Code);
    }

    [Fact]
    public async Task PartlyInstalled_IsDoneWithErrors_AndWarnsInsteadOfAlarming()
    {
        var job = new PatchJob { HostId = _host.Id, Type = JobType.Patch, RequestedBy = "runbook:patchday", Status = JobStatus.Running };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        await AnswerAsync(job, JobOutcome.Succeeded, "3 of 4 update(s) installed, 1 failed: KB5050009 0x800F0991.",
            [new UpdateFailure("2026-11 Cumulative Update (KB5050009)", "KB5050009", "0x800F0991", "Windows cannot apply the update")]);

        // Erledigt, nicht gescheitert: so haelt ein dauerhaft kaputtes Update den Patch-Plan nicht mehr an.
        Assert.Equal(JobStatus.SucceededWithErrors, job.Status);

        var sent = Drain().Single(n => n.HostId == _host.Id);
        Assert.Equal(NotificationEvents.JobFailed, sent.Event); // wer Fehlschlaege abonniert hat, hoert davon
        Assert.Equal(NotificationSeverity.Warning, sent.Severity); // aber als Warnung
        Assert.Contains("done with errors", sent.Title);
    }

    [Fact]
    public async Task NothingInstalled_StaysAFailedJob()
    {
        var job = new PatchJob { HostId = _host.Id, Type = JobType.Patch, RequestedBy = "admin:tester", Status = JobStatus.Running };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        await AnswerAsync(job, JobOutcome.Failed, "No update could be downloaded: KB5050009 0x80246007.",
            [new UpdateFailure("2026-11 Cumulative Update (KB5050009)", "KB5050009", "0x80246007", "The update was not downloaded")]);

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(NotificationSeverity.Critical, Drain().Single(n => n.HostId == _host.Id).Severity);
    }

    [Fact]
    public void UpdateSearch_DefusesWildcardsInTheTerm()
    {
        Assert.Equal("%KB5050009%", HostEndpoints.LikePattern("KB5050009"));
        Assert.Equal(@"%100\%\_cpu%", HostEndpoints.LikePattern("100%_cpu"));
        Assert.Equal(@"%a\\b%", HostEndpoints.LikePattern(@"a\b"));
    }

    [Fact]
    public async Task FailuresOfTheLastJobs_AreCountedPerUpdate_NewestCodeWins()
    {
        var kb = "2026-11 Cumulative Update (KB5050009)";
        async Task FailedJobAsync(DateTime finishedAt, string code, string? json = null)
        {
            _db.Jobs.Add(new PatchJob
            {
                HostId = _host.Id, Type = JobType.Patch, RequestedBy = "runbook:patchday", Status = JobStatus.SucceededWithErrors,
                FinishedAt = finishedAt,
                FailedUpdates = json ?? System.Text.Json.JsonSerializer.Serialize(
                    new List<UpdateFailure> { new(kb, "KB5050009", code, "whatever") }, PullJsonContext.Default.ListUpdateFailure),
            });
            await _db.SaveChangesAsync();
        }

        await FailedJobAsync(new DateTime(2026, 9, 1, 3, 0, 0, DateTimeKind.Utc), "0x80070643");
        await FailedJobAsync(new DateTime(2026, 10, 1, 3, 0, 0, DateTimeKind.Utc), "0x800F0984");
        await FailedJobAsync(new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc), "0x800F0991");
        await FailedJobAsync(new DateTime(2026, 11, 2, 3, 0, 0, DateTimeKind.Utc), "ignoriert", "{kaputtes json");

        List<HostEndpoints.UpdateDto> updates =
        [
            new(kb, null, "KB5050009", true, "Security Updates", new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc), false, null, false, null, null),
            new(".NET 8 Update (KB5050111)", null, "KB5050111", false, "Updates", DateTime.UtcNow, false, null, false, null, null),
        ];

        var result = await HostEndpoints.WithFailuresAsync(_db, _host.Id, updates, CancellationToken.None);

        var cumulative = result.Single(u => u.Name == kb);
        Assert.Equal(3, cumulative.FailedAttempts);
        Assert.Equal("0x800F0991", cumulative.LastFailureCode); // jüngster Versuch
        Assert.Equal(new DateTime(2026, 11, 1, 3, 0, 0, DateTimeKind.Utc), cumulative.LastFailureAt);
        Assert.Equal(0, result.Single(u => u.Name.StartsWith(".NET")).FailedAttempts);
    }

    [Fact]
    public async Task WithoutFailures_TheJobStaysAsBefore()
    {
        var job = new PatchJob { HostId = _host.Id, Type = JobType.Patch, RequestedBy = "admin:tester", Status = JobStatus.Running };
        _db.Jobs.Add(job);
        await _db.SaveChangesAsync();

        await AnswerAsync(job, JobOutcome.Succeeded, "1 of 1 update(s) installed.", null);

        Assert.Equal(JobStatus.Succeeded, job.Status);
        Assert.Null(job.FailedUpdates);
        var result = await ChangelogEndpoints.JobUpdatesAsync(job.Id, _db, CancellationToken.None);
        Assert.Empty(Assert.IsAssignableFrom<IValueHttpResult>(result).Value as IEnumerable<ChangelogEndpoints.JobUpdateDto> ?? []);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
