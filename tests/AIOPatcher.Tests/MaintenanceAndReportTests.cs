using System.Security.Cryptography;
using AIOPatcher.Agent.Maintenance;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Security;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Modules;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Tests;

public sealed class SelfUpdateTests
{
    [Fact]
    public void Signature_FromReleaseKey_IsAccepted_OthersRejected()
    {
        using var release = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var attacker = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var publicKey = Convert.ToBase64String(release.ExportSubjectPublicKeyInfo());
        var hash = SHA256.HashData("agent binary"u8.ToArray());

        var good = Convert.ToBase64String(release.SignHash(hash, DSASignatureFormat.Rfc3279DerSequence));
        var forged = Convert.ToBase64String(attacker.SignHash(hash, DSASignatureFormat.Rfc3279DerSequence));
        var otherFile = SHA256.HashData("other binary"u8.ToArray());

        Assert.True(SelfMaintenance.VerifySignature(publicKey, hash, good));
        Assert.False(SelfMaintenance.VerifySignature(publicKey, hash, forged));
        Assert.False(SelfMaintenance.VerifySignature(publicKey, otherFile, good));
        Assert.False(SelfMaintenance.VerifySignature(publicKey, hash, "not-base64!"));
    }

    [Theory]
    [InlineData("0.2.0", "0.1.0", true)]
    [InlineData("0.2.0", "0.2.0", false)]
    [InlineData("0.2.0", "0.3.0", false)]
    [InlineData("0.2.0", "0.1.0+abc123", true)]
    [InlineData("0.2.0", null, true)]
    public void IsNewer_ComparesVersions(string available, string? installed, bool expected) =>
        Assert.Equal(expected, AgentDownloads.IsNewer(available, installed));

    [Fact]
    public void RuntimeId_ForOsAndArchitecture()
    {
        Assert.Equal("linux-arm64", AgentDownloads.RuntimeId(OsFamily.Linux, "arm64"));
        Assert.Equal("win-x64", AgentDownloads.RuntimeId(OsFamily.Windows, "x64"));
        Assert.Null(AgentDownloads.RuntimeId(OsFamily.Windows, "arm64"));
        Assert.Null(AgentDownloads.RuntimeId(OsFamily.Linux, null)); // alter Agent ohne Angabe
    }

    [Fact]
    public void ApiToken_FormatAndHash()
    {
        var token = ApiTokenAuthenticationHandler.NewToken();
        Assert.StartsWith("aiop_", token);
        Assert.Equal(53, token.Length);
        Assert.Equal(ApiTokenAuthenticationHandler.Hash(token), ApiTokenAuthenticationHandler.Hash(" " + token + " "));
        Assert.NotEqual(ApiTokenAuthenticationHandler.Hash(token), ApiTokenAuthenticationHandler.Hash(ApiTokenAuthenticationHandler.NewToken()));
    }
}

public sealed class ReportTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public ReportTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
    }

    [Fact]
    public async Task Report_FlagsOverdueSecurityAndKev_AsNotCompliant()
    {
        var now = DateTime.UtcNow;
        var site = new Site { Name = "Kunde" };
        ManagedHost Host(string name) => new() { Site = site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = now };
        var clean = Host("clean");
        var overdue = Host("overdue");
        var kev = Host("kev");
        var fresh = Host("=fresh"); // Formel-Injektion in CSV abfangen
        _db.Hosts.AddRange(clean, overdue, kev, fresh);
        _db.PendingUpdates.Add(new PendingUpdate { Host = overdue, Name = "openssl", IsSecurity = true, FirstSeenAt = now.AddDays(-20) });
        _db.PendingUpdates.Add(new PendingUpdate { Host = kev, Name = "xz", IsSecurity = true, IsKev = true, Cves = "CVE-2024-3094", FirstSeenAt = now.AddDays(-1) });
        _db.CveInfos.Add(new CveInfo { Id = "CVE-2024-3094", IsKev = true });
        _db.PendingUpdates.Add(new PendingUpdate { Host = fresh, Name = "curl", IsSecurity = true, FirstSeenAt = now.AddDays(-2) });
        _db.Jobs.Add(new PatchJob { Host = clean, Type = JobType.Patch, Status = JobStatus.Succeeded, RequestedBy = "scheduler", FinishedAt = now.AddDays(-3) });
        await _db.SaveChangesAsync();

        var report = await ReportEndpoints.BuildAsync(_db, new AIOPatcherOptions(), null, 30, 14, CancellationToken.None);

        Assert.Equal(4, report.Summary.Hosts);
        Assert.Equal(2, report.Summary.Compliant);
        Assert.Equal(50, report.Summary.CompliancePercent);
        Assert.False(report.Hosts.Single(h => h.Host == "overdue").Compliant);
        Assert.False(report.Hosts.Single(h => h.Host == "kev").Compliant);
        Assert.True(report.Hosts.Single(h => h.Host == "=fresh").Compliant);
        Assert.Equal(1, report.Hosts.Single(h => h.Host == "clean").JobsSucceeded);

        var csv = ReportEndpoints.ToCsv(report);
        Assert.Contains("\"'=fresh\"", csv);
        Assert.DoesNotContain(",=fresh,", csv);
    }

    /// <summary>Distro-Upgrade-Bericht: nur Linux, Blocker zuerst, nie geprüfte Hosts zuletzt, Befunde im CSV.</summary>
    [Fact]
    public async Task ReleaseReport_SortsBlockersFirst_AndCountsStates()
    {
        L.Use("en"); // der Bericht nennt die Phase der Unterstützung im Klartext
        var now = DateTime.UtcNow;
        // Fester Stichtag für das Support-Ende: Sonst würde die Reihenfolge kippen, sobald jammy aus der Unterstützung läuft.
        var today = new DateOnly(2026, 12, 5);
        var site = new Site { Name = "Homelab" };
        ManagedHost Host(string name, OsFamily family = OsFamily.Linux) =>
            new() { Site = site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = now, OsFamily = family };
        var blocked = Host("blocked");
        var ready = Host("ready");
        var newest = Host("newest");
        var never = Host("never");
        var windows = Host("win01", OsFamily.Windows);
        _db.Hosts.AddRange(blocked, ready, newest, never, windows);
        await _db.SaveChangesAsync();

        await ReleaseServerModule.StoreAsync(_db, blocked.Id, new ReleaseReadinessReport("debian", "bookworm", "12", "trixie",
            ReleaseReadinessReport.Methods.Apt, true, [new ReadinessFinding(ReadinessCodes.HeldPackages, ReadinessSeverity.Blocker, "linux-image-amd64")], now), CancellationToken.None);
        await ReleaseServerModule.StoreAsync(_db, ready.Id, new ReleaseReadinessReport("ubuntu", "jammy", "22.04", "24.04",
            ReleaseReadinessReport.Methods.DoReleaseUpgrade, true, [new ReadinessFinding(ReadinessCodes.RiskyServices, ReadinessSeverity.Warning, "postgresql")], now), CancellationToken.None);
        await ReleaseServerModule.StoreAsync(_db, newest.Id, new ReleaseReadinessReport("debian", "forky", "14", null,
            ReleaseReadinessReport.Methods.Apt, false, [], now), CancellationToken.None);

        var report = await ReportEndpoints.BuildReleaseAsync(_db, new AIOPatcherOptions(), new FeatureFlags(new AIOPatcherOptions()), null, ReleaseChannels.Stable, CancellationToken.None, today);

        Assert.True(report.Enabled);
        Assert.Equal(4, report.Summary.Hosts); // der Windows-Host steht nicht im Bericht
        Assert.Equal(new[] { "blocked", "ready", "newest", "never" }, report.Hosts.Select(h => h.Host).ToArray());
        Assert.Equal(1, report.Summary.Blocked);
        Assert.Equal(1, report.Summary.Ready);
        Assert.Equal(1, report.Summary.Newest);
        Assert.Equal(1, report.Summary.Unchecked);
        Assert.Equal("trixie", report.Hosts[0].TargetName);
        Assert.Equal(1, report.Hosts[0].Blockers);
        Assert.Null(report.Hosts[3].CheckedAt);

        // Support-Ende: bookworm wird von Debian LTS getragen, jammy läuft in weniger als einem halben Jahr aus.
        Assert.Equal(0, report.Summary.Unsupported);
        Assert.Equal(1, report.Summary.SupportEnding);
        Assert.Equal(SupportState.Extended, report.Hosts[0].Support?.State);
        Assert.Equal(SupportState.EndingSoon, report.Hosts[1].Support?.State);
        Assert.Null(report.Hosts[2].Support); // forky: noch kein Zeitplan

        var csv = ReportEndpoints.ToCsv(report);
        Assert.Contains("heldPackages", csv);
        Assert.Contains("linux-image-amd64", csv);
        Assert.Contains("2027-05-31", csv);
        Assert.Contains("ends soon", csv);
    }

    /// <summary>Schalter aus: der Bericht bleibt leer, statt alte Stände zu zeigen.</summary>
    [Fact]
    public async Task ReleaseReport_FeatureOff_IsEmpty()
    {
        _db.Hosts.Add(new ManagedHost { Site = new Site { Name = "Homelab" }, Name = "deb", Hostname = "deb", CertificateThumbprint = "deb" });
        await _db.SaveChangesAsync();
        var options = new AIOPatcherOptions { LockedFeatures = nameof(Feature.ReleaseReadiness) };

        var report = await ReportEndpoints.BuildReleaseAsync(_db, options, new FeatureFlags(options), null, ReleaseChannels.Stable, CancellationToken.None);

        Assert.False(report.Enabled);
        Assert.Empty(report.Hosts);
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }
}
