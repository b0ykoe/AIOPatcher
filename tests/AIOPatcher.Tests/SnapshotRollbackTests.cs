using System.Text.Json.Nodes;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Integrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

/// <summary>
/// Der Weg zurück: Snapshots einer Maschine lesen und auf einen zurückrollen. Zurückrollen vernichtet alles, was
/// seit dem Snapshot passiert ist – deshalb eigener Schalter, nur Admins, und offene Aufträge des Hosts sind danach
/// beendet, damit der zurückgerollte Host nicht denselben Auftrag wieder abholt.
/// </summary>
public sealed class SnapshotRollbackTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    private static long Epoch(DateTime t) => new DateTimeOffset(t).ToUnixTimeSeconds();

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public SnapshotRollbackTests()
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

    /// <summary>Proxmox: "current" ist der laufende Zustand und kein Snapshot; der jüngste steht oben.</summary>
    [Fact]
    public void ProxmoxSnapshots_AreParsed_WithoutTheCurrentState()
    {
        var snapshots = ProxmoxProvider.ParseSnapshots(JsonNode.Parse($$"""
            [{"name":"current","digest":"x","running":1},
             {"name":"aiop_20261205_094623","snaptime":{{Epoch(Now.AddHours(-2))}},"description":"AIOPatcher before release upgrade to trixie (web01)"},
             {"name":"vor-umbau","snaptime":{{Epoch(Now.AddDays(-30))}},"description":" "},
             {"name":"aiop_20261101_030000","snaptime":{{Epoch(Now.AddDays(-34))}},"description":"AIOPatcher manual (web01)"}]
            """));

        Assert.Equal(["aiop_20261205_094623", "vor-umbau", "aiop_20261101_030000"], snapshots.Select(s => s.Name));
        Assert.Equal([true, false, true], snapshots.Select(s => s.ByAioPatcher));
        Assert.Equal(Now.AddHours(-2), snapshots[0].CreatedAt);
        Assert.StartsWith("AIOPatcher before release upgrade", snapshots[0].Description);
        Assert.Null(snapshots[1].Description); // nur Leerzeichen: keine Beschreibung
        Assert.Null(snapshots[0].SizeBytes); // Proxmox nennt die Belegung eines Snapshots nicht

        Assert.Empty(ProxmoxProvider.ParseSnapshots(JsonNode.Parse("""[{"name":"current"}]""")));
        Assert.Empty(ProxmoxProvider.ParseSnapshots(null));
    }

    /// <summary>
    /// Hetzner: Snapshots sind Images. Der Name von AIOPatcher steht am Anfang der Beschreibung; ein Image ohne ihn
    /// läuft unter seiner ID, damit es ansprechbar bleibt. Images anderer Server gehören nicht in die Liste.
    /// </summary>
    [Fact]
    public void HetznerSnapshots_TakeTheNameFromTheDescription()
    {
        var snapshots = HetznerCloudProvider.ParseSnapshots(JsonNode.Parse("""
            {"images":[
              {"id":4711,"description":"aiop_20261205_094623 AIOPatcher before release upgrade to trixie (web01)","created":"2026-12-05T10:00:00+00:00","image_size":12.5,"created_from":{"id":"99"}},
              {"id":4712,"description":"handmade before migration","created":"2026-11-01T03:00:00+00:00","image_size":11.0,"created_from":{"id":"99"}},
              {"id":4713,"description":"aiop_20260101_000000 other server","created":"2026-01-01T00:00:00+00:00","created_from":{"id":"77"}}
            ]}
            """), "99");

        Assert.Equal(["aiop_20261205_094623", "4712"], snapshots.Select(s => s.Name));
        Assert.True(snapshots[0].ByAioPatcher);
        Assert.False(snapshots[1].ByAioPatcher);
        Assert.Equal(new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc), snapshots[0].CreatedAt);
        Assert.Equal((long)(12.5 * 1024 * 1024 * 1024), snapshots[0].SizeBytes);
        Assert.Empty(HetznerCloudProvider.ParseSnapshots(JsonNode.Parse("""{"images":[]}"""), "99"));
    }

    /// <summary>
    /// Nach dem Zurückrollen weiß der Host nichts mehr von seinen Aufträgen: Ein wartender würde sonst gleich wieder
    /// abgeholt – womöglich genau das Upgrade, das eben schiefgegangen ist.
    /// </summary>
    [Fact]
    public async Task Rollback_EndsTheOpenJobsOfThatHost_AndLeavesTheOthers()
    {
        // Je Host gibt es höchstens einen offenen Auftrag (Unique-Index), also ein Host mit laufendem und einer mit
        // wartendem Auftrag.
        var site = new Site { Name = "Homelab" };
        var upgrading = new ManagedHost { Site = site, Name = "web01", Hostname = "web01", CertificateThumbprint = "a" };
        var waiting = new ManagedHost { Site = site, Name = "web02", Hostname = "web02", CertificateThumbprint = "b" };
        var other = new ManagedHost { Site = site, Name = "web03", Hostname = "web03", CertificateThumbprint = "c" };
        _db.Hosts.AddRange(upgrading, waiting, other);

        var running = new PatchJob { Host = upgrading, Type = JobType.ReleaseUpgrade, RequestedBy = "admin:test", Status = JobStatus.Running, StartedAt = Now.AddMinutes(-30) };
        var done = new PatchJob { Host = upgrading, Type = JobType.Patch, RequestedBy = "admin:test", Status = JobStatus.Succeeded, FinishedAt = Now.AddDays(-1), Result = "4 updates installed" };
        var queued = new PatchJob { Host = waiting, Type = JobType.Patch, RequestedBy = "admin:test", Status = JobStatus.Queued, ProtectedSecret = "secret" };
        var elsewhere = new PatchJob { Host = other, Type = JobType.Patch, RequestedBy = "admin:test", Status = JobStatus.Queued };
        _db.Jobs.AddRange(running, done, queued, elsewhere);
        await _db.SaveChangesAsync();

        var ended = await OsInventoryEndpoints.EndOpenJobsAsync(_db, upgrading.Id, "aiop_20261205_094623", Now, CancellationToken.None)
                    + await OsInventoryEndpoints.EndOpenJobsAsync(_db, waiting.Id, "aiop_20261205_094623", Now, CancellationToken.None);
        await _db.SaveChangesAsync();

        Assert.Equal(2, ended);
        Assert.Equal(JobStatus.Failed, running.Status);
        Assert.Equal(JobStatus.Cancelled, queued.Status);
        Assert.Equal(Now, running.FinishedAt);
        Assert.Contains("aiop_20261205_094623", running.Result);
        Assert.Null(queued.ProtectedSecret); // Passwort nie liegen lassen

        // Fertige Aufträge und die anderer Hosts bleiben, wie sie sind
        Assert.Equal(JobStatus.Succeeded, done.Status);
        Assert.Equal("4 updates installed", done.Result);
        Assert.Equal(JobStatus.Queued, elsewhere.Status);
    }

    /// <summary>Ab Werk ist der Schalter aus und er zählt als hohes Risiko; Snapshots anlegen bleibt harmlos.</summary>
    [Fact]
    public void Rollback_IsOffByDefault_AndRatedHigh()
    {
        var definition = FeatureFlags.Definitions.Single(d => d.Feature == Feature.SnapshotRollback);

        Assert.False(definition.Default);
        Assert.Equal(FeatureRisk.High, definition.Risk);
        Assert.Equal("integrations", definition.Group);

        var features = new FeatureFlags(new AIOPatcherOptions());
        Assert.False(features.IsOn(Feature.SnapshotRollback));
        Assert.True(features.IsOn(Feature.SnapshotTests));
        Assert.Contains("Roll back to a snapshot", FeatureFlags.DisabledMessage(Feature.SnapshotRollback));
    }
}
