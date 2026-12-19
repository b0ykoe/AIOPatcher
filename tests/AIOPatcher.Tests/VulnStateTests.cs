using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Endpoints;
using AIOPatcher.Server.Options;
using AIOPatcher.Server.Services;
using AIOPatcher.Server.Services.Notifications;
using AIOPatcher.Server.Services.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;

namespace AIOPatcher.Tests;

/// <summary>
/// Drei Fälle, die das Dashboard auseinanderhält: Es gibt einen Fix, es gibt noch keinen, oder die Distribution hält die Lücke für
/// unwichtig. Dazu: warum es keinen gibt, „akzeptieren, bis ein Update da ist“ und die Nachricht, sobald eins erscheint.
/// </summary>
public sealed class VulnStateTests : IDisposable
{
    private const string Ssh = "CVE-2026-1001";
    private const string Tls = "CVE-2026-1002";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly Notifier _notifier = new();
    private readonly Site _site = new() { Name = "Home" };
    private readonly ManagedHost _host;
    private readonly DateTime _now = DateTime.UtcNow;

    public VulnStateTests()
    {
        L.Use("en");
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.Migrate();
        _host = Host("deb01");
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
    }

    // --- Einteilung ------------------------------------------------------------------------------------

    [Fact]
    public async Task EveryCase_GetsItsState_OnTheListAndTheCvePage()
    {
        Rated("openssh", Ssh);
        Kev(Ssh, Tls);
        Open(_host, Ssh, "openssh", debian: true);
        Open(_host, Tls, "openssl", fixedIn: "3.5.5-1");
        var other = Host("deb02");
        Open(other, Ssh, "openssh"); // gleiches Paket, aber nicht von Debian gebaut: Debians Urteil gilt dafür nicht
        Update(other, "libssl3", Tls);
        await _db.SaveChangesAsync();

        var list = await List();
        var ssh = Assert.Single(list, v => v.Cve == Ssh);
        Assert.Equal([("deb01", VulnState.NotRelevant), ("deb02", VulnState.NoFix)], ssh.Hosts.Select(h => (h.HostName, h.State)));
        Assert.Equal(VulnState.NoFix, ssh.State); // das Dringendste zählt
        var tls = Assert.Single(list, v => v.Cve == Tls);
        Assert.Equal([("deb01", VulnState.Fixable, "3.5.5-1"), ("deb02", VulnState.Fixable, null)], tls.Hosts.Select(h => (h.HostName, h.State, h.FixedIn)));

        var page = await CveLookupService.AffectedHostsAsync(Ssh, _db, default);
        Assert.Equal([("deb01", VulnState.NotRelevant, "Debian:13"), ("deb02", VulnState.NoFix, "Debian:13")],
            page.Select(h => (h.HostName, h.State, h.Distribution)).Order());

        // Ist der nicht eingestufte Host erledigt oder akzeptiert, bleibt nur „nicht relevant“ übrig
        Accept(Ssh, other, untilFix: true);
        await _db.SaveChangesAsync();
        ssh = Assert.Single(await List(), v => v.Cve == Ssh);
        Assert.Equal((VulnState.NotRelevant, false), (ssh.State, ssh.Acknowledged));
    }

    [Fact]
    public async Task Container_IsFixable_OnceThereIsANewerImage()
    {
        Kev(Tls);
        var container = Container("web", Tls);
        await _db.SaveChangesAsync();
        Assert.Equal(VulnState.NoFix, await State());

        NewImage(container);
        await _db.SaveChangesAsync();
        Assert.Equal(VulnState.Fixable, await State());

        async Task<VulnState> State()
        {
            var row = Assert.Single(await List());
            var page = Assert.Single(await CveLookupService.AffectedContainersAsync(Tls, _db, default));
            Assert.Equal(row.Containers[0].State, page.State);
            Assert.Equal(row.Containers[0].State, row.State);
            return row.State;
        }
    }

    // --- Was die Distribution sagt ---------------------------------------------------------------------

    [Fact]
    public void OsvRecord_KnowsTheMissingFix_AndDebiansOwnBuilds()
    {
        var record = DistroRecord.Parse(JsonNode.Parse(DebianRecord(Ssh, "openssh", "1:10.0p1-7+deb13u5", "1:10.0p1-7", "1:10.0p1-7+deb13u4"))!);

        Assert.Equal("1:10.0p1-7+deb13u5", record.MissingFix("Debian:13", "openssh", "1:10.0p1-7+deb13u4"));
        Assert.Null(record.MissingFix("Debian:13", "openssh", "1:10.0p1-7+deb13u5")); // schon installiert
        Assert.Null(record.MissingFix("Debian:12", "openssh", "1:9.2p1-2")); // anderes Release
        Assert.Null(DistroRecord.Empty.MissingFix("Debian:13", "openssh", "1"));

        Assert.True(record.IsDebianBuild("openssh", "1:10.0p1-7+deb13u4"));
        Assert.True(record.IsDebianBuild("openssh", "1:10.0p1-7+b2")); // nur neu gebaut, dieselbe Quelle
        Assert.False(record.IsDebianBuild("openssh", "1:10.0p1-7~vendor1"));
        Assert.False(record.IsDebianBuild("openssh", null));
    }

    [Fact]
    public void DebianNote_JoinsWrappedLines_AndSortsOutLinks()
    {
        var note = DistroNote.ParseDebian(Ssh, """
            <h1>CVE-2026-1001</h1><h2>Notes</h2><pre>[bookworm] - openssh &lt;postponed&gt; (Minor issue)<br/>[trixie] - openssh &lt;no-dsa&gt; (Minor issue, DoS)<br/><a href="https://example.org/c/1">https://example.org/c/1</a><br/>Only affects builds without PAM &amp; with musl,<br/>so the binary packages are not affected.<br/></pre><hr>
            """);

        Assert.NotNull(note);
        Assert.Equal("Only affects builds without PAM & with musl, so the binary packages are not affected.", note.Text);
        Assert.Equal([("bookworm", "postponed", "Minor issue"), ("trixie", "no-dsa", "Minor issue, DoS")], note.Entries.Select(e => (e.Release, e.State, e.Reason)));
        Assert.Equal($"https://security-tracker.debian.org/tracker/{Ssh}", note.Url);

        // Auf der Seite steht nur, was die eigenen Systeme betrifft
        Assert.Equal(["trixie"], note.For([("Debian:13", "openssh"), ("Ubuntu:24.04", "openssh"), ("Debian:12", "nginx"), (null, "openssh")]).Entries.Select(e => e.Release));

        Assert.Null(DistroNote.ParseDebian(Ssh, "<h1>no notes</h1>"));
        Assert.Null(DistroNote.ParseDebian(Ssh, "<h2>Notes</h2><pre>https://example.org/only-a-link</pre>"));
    }

    [Fact]
    public void UbuntuNote_TakesTheMitigation_AndTheStateOfEachRelease()
    {
        var note = DistroNote.ParseUbuntu(Ssh, JsonNode.Parse("""
            {
              "notes": [ { "author": "a", "note": "Only affects builds\nwithout PAM." }, { "author": "b", "note": "Priority reason: local only" } ],
              "mitigation": "Disable password\nlogin.",
              "packages": [ { "name": "openssh", "statuses": [
                { "release_codename": "noble", "status": "deferred", "description": "2026-01-01" },
                { "release_codename": "trusty", "status": "DNE", "description": "" } ] } ]
            }
            """)!);

        Assert.NotNull(note);
        Assert.Equal(("Only affects builds without PAM.", "Disable password login."), (note.Text, note.Mitigation));
        Assert.Equal(("noble", "deferred"), note.For([("Ubuntu:24.04", "openssh")]).Entries.Select(e => (e.Release, e.State)).Single());
        Assert.Null(DistroNote.ParseUbuntu(Ssh, JsonNode.Parse("{}")!));
    }

    [Fact]
    public void KevLinks_SkipNvd()
    {
        Assert.Equal(["https://vendor.example/advisory", "https://example.org/b"],
            CveLookupService.KevLinks($"https://vendor.example/advisory ; https://example.org/b; https://nvd.nist.gov/vuln/detail/{Ssh}"));
        Assert.Empty(CveLookupService.KevLinks(null));
    }

    // --- Abgleich --------------------------------------------------------------------------------------

    /// <summary>Der Abgleich merkt sich je Lücke, ob es einen Fix gibt und woher das Paket stammt. Ist die Quelle weg, gilt der letzte Stand.</summary>
    [Fact]
    public async Task Scan_StoresTheFix_AndKeepsIt_WhenTheSourceIsDown()
    {
        Rated("openssh", Ssh);
        Installed("openssh-server", "openssh", "1:10.0p1-7");
        await _db.SaveChangesAsync();
        string? fixedIn = null;
        var down = false;
        var service = Service(url => url switch
        {
            _ when url.Contains("kev-data") || url.Contains("cisa.gov") => Json($$"""
                { "vulnerabilities": [ { "cveID": "{{Ssh}}", "vulnerabilityName": "Example", "dateAdded": "2026-04-01", "dueDate": "2026-04-22",
                  "requiredAction": "Apply mitigations.", "notes": "https://vendor.example/a", "knownRansomwareCampaignUse": "Unknown" } ] }
                """),
            _ when url.Contains("querybatch") => Json($$"""{ "results": [ { "vulns": [ { "id": "DEBIAN-{{Ssh}}" } ] } ] }"""),
            _ when url.EndsWith($"/vulns/DEBIAN-{Ssh}") && !down => Json(DebianRecord(Ssh, "openssh", fixedIn, "1:10.0p1-7")),
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        });

        await service.RunOnceAsync(_db, default);
        var info = await _db.CveInfos.AsNoTracking().SingleAsync(c => c.Id == Ssh);
        Assert.Equal(("Apply mitigations.", new DateTime(2026, 4, 22), "https://vendor.example/a"), (info.KevAction, info.KevDueDate, info.KevNotes));
        var row = await Row();
        Assert.Equal((true, null), (row.DebianBuild, row.FixedIn));
        Assert.Equal(VulnState.NotRelevant, Assert.Single(await List()).State);

        down = true;
        await service.RescanInstalledAsync(_db, _host.Id, Ssh, default);
        Assert.True((await Row()).DebianBuild);

        (down, fixedIn) = (false, "1:10.0p1-7+deb13u5");
        await service.RescanInstalledAsync(_db, _host.Id, Ssh, default);
        Assert.Equal("1:10.0p1-7+deb13u5", (await Row()).FixedIn);
        Assert.Equal(VulnState.Fixable, Assert.Single(await List()).State);

        Task<HostVulnerability> Row() => _db.HostVulnerabilities.AsNoTracking().SingleAsync();
    }

    // --- Akzeptieren, bis ein Update da ist --------------------------------------------------------------

    [Fact]
    public async Task AcceptedUntilFix_IsOpenAgain_OnceSomethingHelps()
    {
        Kev(Ssh);
        var row = Open(_host, Ssh, "openssh");
        Accept(Ssh, null, untilFix: true);
        await _db.SaveChangesAsync();
        Assert.Equal((true, 0), (await Accepted(), await KevCount()));

        row.FixedIn = "2"; // veröffentlicht, der Host meldet es noch nicht
        await _db.SaveChangesAsync();
        Assert.Equal((false, 1), (await Accepted(), await KevCount()));

        _db.HostVulnerabilities.Remove(row);
        Update(_host, "openssh-server", Ssh);
        await _db.SaveChangesAsync();
        Assert.Equal((false, 1), (await Accepted(), await KevCount()));

        // Dauerhaft akzeptiert heißt: auch mit Update
        Accept(Ssh, _host, untilFix: false);
        await _db.SaveChangesAsync();
        Assert.Equal((true, 0), (await Accepted(), await KevCount()));

        async Task<bool> Accepted()
        {
            var listed = Assert.Single(await List()).Acknowledged;
            Assert.Equal(listed, Assert.Single(await CveLookupService.AffectedHostsAsync(Ssh, _db, default)).Acknowledged);
            return listed;
        }

        async Task<int> KevCount() => (await HostUpdates.LoadAsync(_db, [_host.Id], _now, default))[_host.Id].KevCves.Count;
    }

    // --- Nachricht, sobald es einen Fix gibt -------------------------------------------------------------

    [Fact]
    public async Task FixWatch_TellsOnce_WhenAnUpdateAppears()
    {
        Kev(Ssh);
        var second = Host("deb02");
        var rows = new[] { Open(_host, Ssh, "openssh"), Open(second, Ssh, "openssh") };
        await Watch();
        var found = Assert.Single(Messages()); // entdeckt, ohne Fix: eine Warnung für beide Hosts
        Assert.Equal((NotificationEvents.KevDetected, $"/cves/{Ssh}", NotificationSeverity.Warning), (found.Event, found.LinkPath, found.Severity));
        Assert.Contains("no fix yet", found.Title);
        Assert.Contains("deb01, deb02", found.Message);
        await Watch(hours: 12);
        Assert.Empty(Messages()); // nur einmal

        _db.HostVulnerabilities.RemoveRange(rows);
        Update(_host, "openssh-server", Ssh);
        Update(second, "openssh-server", Ssh);
        await _db.SaveChangesAsync();
        await CveService.ApplyScoresAsync(_db, _notifier, default);
        Assert.Empty(Messages()); // das Update meldet FixWatch, nicht zusätzlich „aktiv ausgenutzt“
        await Watch();

        var message = Assert.Single(Messages()); // eine für beide Hosts
        Assert.Equal((NotificationEvents.FixAvailable, $"/cves/{Ssh}", NotificationSeverity.Critical), (message.Event, message.LinkPath, message.Severity));
        Assert.Contains(Ssh, message.Title);
        Assert.Contains("deb01 (openssh-server)", message.Message);
        Assert.Contains("deb02", message.Message);

        await CveService.ApplyScoresAsync(_db, _notifier, default);
        await Watch();
        Assert.Empty(Messages());
        Assert.Empty(_db.VulnerabilityWatches);
    }

    [Fact]
    public async Task FixWatch_FollowsWhatWasAccepted()
    {
        // Nicht aktiv ausgenutzt: nur die eine, auf deren Update jemand wartet
        Open(_host, Ssh, "openssh");
        Open(_host, Tls, "openssl");
        Accept(Ssh, _host, untilFix: true);
        // Aktiv ausgenutzt, aber dauerhaft akzeptiert: keine Nachricht mehr
        Kev("CVE-2026-1003");
        Open(_host, "CVE-2026-1003", "nginx");
        Accept("CVE-2026-1003", null, untilFix: false);
        await Watch();
        Assert.Equal([Ssh], _db.VulnerabilityWatches.Select(w => w.CveId));

        await _db.HostVulnerabilities.ExecuteDeleteAsync();
        Update(_host, "everything", $"{Ssh},{Tls},CVE-2026-1003");
        await Watch();
        var message = Assert.Single(Messages());
        Assert.Equal(NotificationSeverity.Warning, message.Severity);
        Assert.Contains(Ssh, message.Title);
        Assert.DoesNotContain("CVE-2026-1003", message.Message);
    }

    [Fact]
    public async Task FixWatch_TellsAboutANewerImage_OnlyWhileTheContainerRuns()
    {
        Kev(Tls);
        var container = Container("web", Tls);
        await Watch();
        Assert.Equal("web", Assert.Single(_db.VulnerabilityWatches).Container);
        Assert.Contains("deb01/web", Assert.Single(Messages()).Message);

        container.State = "exited";
        NewImage(container);
        await Watch();
        Assert.Empty(Messages());

        container.State = "running";
        await Watch();
        Assert.Contains("deb01/web", Assert.Single(Messages()).Message);
    }

    [Fact]
    public async Task FixWatch_SaysSo_WhenAPublishedFixDoesNotArrive()
    {
        Kev(Ssh);
        Open(_host, Ssh, "openssh", fixedIn: "1:10.0p1-7+deb13u5");
        await Watch();
        var found = Assert.Single(Messages());
        Assert.Equal((NotificationEvents.KevDetected, NotificationSeverity.Critical), (found.Event, found.Severity));
        Assert.Contains("fix published", found.Title);
        await Watch(hours: 1);
        Assert.Empty(Messages()); // der nächste Scan bringt es meist
        await Watch(hours: 50);
        var message = Assert.Single(Messages());
        Assert.Contains("does not reach", message.Title);
        Assert.Contains("1:10.0p1-7+deb13u5", message.Message);
        await Watch(hours: 100);
        Assert.Empty(Messages()); // nur einmal

        // Kommt das Update doch noch, ist das eine eigene Nachricht wert
        await _db.HostVulnerabilities.ExecuteDeleteAsync();
        Update(_host, "openssh-server", Ssh);
        await Watch(hours: 101);
        Assert.Contains("an update is available", Assert.Single(Messages()).Title);
    }

    /// <summary>Was Debian bei sich für unwichtig hält, meldet sich nicht; erst wenn es doch einen Fix oder ein anderes Urteil gibt.</summary>
    [Fact]
    public async Task NotRelevant_StaysQuiet_UntilThatChanges()
    {
        Kev(Ssh, Tls);
        Rated("openssh", Ssh);
        Rated("libfoo", Tls);
        var row = Open(_host, Ssh, "openssh", debian: true);
        var container = Container("web", Tls, debian: true);
        NewImage(container); // neueres Image, aber kein Fix dafür: Debian hält die Lücke ja für unwichtig
        await Watch();
        await CveService.NotifyImageKevAsync(_db, _notifier, [Scanned(container)], default);
        Assert.Empty(Messages());
        Assert.All(await List(), v => Assert.Equal((VulnState.NotRelevant, true), (v.State, v.Unimportant)));

        await _db.DebianUrgencies.Where(u => u.Source == "openssh").ExecuteDeleteAsync();
        await Watch(hours: 1);
        var message = Assert.Single(Messages());
        Assert.Equal((NotificationEvents.KevDetected, NotificationSeverity.Warning), (message.Event, message.Severity));

        _db.HostVulnerabilities.Remove(row);
        Update(_host, "openssh-server", Ssh);
        await Watch(hours: 2);
        Assert.Equal(NotificationEvents.FixAvailable, Assert.Single(Messages()).Event);
    }

    /// <summary>Image-Abgleich und FixWatch teilen sich die Arbeit: zu jeder Lücke im Image genau eine Nachricht je Schritt.</summary>
    [Fact]
    public async Task ImageVulnerability_IsReportedOnce_WithAndWithoutANewerImage()
    {
        Kev(Ssh, Tls);
        var waiting = Container("web", Tls);
        var fixable = Container("proxy", Ssh);
        NewImage(fixable);
        ImagePackageSet[] sets = [Scanned(waiting), Scanned(fixable)];
        var first = await Run(hours: 0);
        Assert.Equal([(NotificationSeverity.Warning, false), (NotificationSeverity.Critical, true)],
            first.Select(m => (m.Severity, m.Title.Contains("proxy"))).Order());
        Assert.All(first, m => Assert.Equal(NotificationEvents.KevDetected, m.Event));
        Assert.Empty(await Run(hours: 12));

        NewImage(waiting);
        Assert.Equal(NotificationEvents.FixAvailable, Assert.Single(await Run(hours: 24)).Event);
        Assert.Empty(await Run(hours: 36));

        // Wer auf das Update gewartet hat, bekommt ebenfalls nur die eine Nachricht
        var accepted = Container("wiki", "CVE-2026-1003");
        Kev("CVE-2026-1003");
        Accept("CVE-2026-1003", null, untilFix: true);
        sets = [Scanned(accepted)];
        Assert.Empty(await Run(hours: 48));
        NewImage(accepted);
        Assert.Equal(NotificationEvents.FixAvailable, Assert.Single(await Run(hours: 60)).Event);
        Assert.Empty(await Run(hours: 72));

        async Task<List<Notification>> Run(double hours)
        {
            await _db.SaveChangesAsync();
            await CveService.NotifyImageKevAsync(_db, _notifier, [.. sets], default);
            await Watch(hours);
            return Messages();
        }
    }

    /// <summary>Containers-Reiter, Stacks und die Liste je Container sagen dasselbe wie die Sicherheitsseite, Lücke für Lücke.</summary>
    [Fact]
    public async Task ContainerTab_AgreesWithTheSecurityPage()
    {
        string[] more = ["CVE-2026-1003", "CVE-2026-1004", "CVE-2026-1005"];
        Kev(Ssh, Tls, more[0], more[1]);
        Rated("libfoo", Tls);
        Rated("libfoo", more[2]);
        var waiting = Container("web", Ssh);                    // kein neueres Image
        Image(waiting, Tls, debian: true);                      // Debian: unwichtig
        Image(waiting, more[0]);                                // akzeptiert, bis es etwas Neues gibt
        Image(waiting, more[2], debian: true);                  // unwichtig, nicht aktiv ausgenutzt
        var fixable = Container("proxy", Ssh);
        Image(fixable, Tls);                                    // gleicher Name, aber nicht von Debian gebaut
        Image(fixable, Tls, debian: true, package: "libfoo2");  // dieselbe Lücke in einem zweiten Paket zählt einmal
        Image(fixable, more[0]);
        Image(fixable, more[1]);                                // dauerhaft akzeptiert
        NewImage(fixable);
        Container("old", Tls, debian: true).State = "exited";
        Accept(more[0], null, untilFix: true);
        Accept(more[1], _host, untilFix: false);
        await _db.SaveChangesAsync();
        foreach (var c in _db.Containers.Local)
        {
            _db.ImagePackageSets.Add(new ImagePackageSet { ImageId = c.ImageId!, Packages = "[]", Format = "dpkg", Ecosystem = "Debian:13", PackageCount = 9, ScannedAt = _now });
        }

        await _db.SaveChangesAsync();

        var tab = (await HostEndpoints.ContainersAsync(_db, _host.Id, default)).ToDictionary(c => c.Name, c => c.Vulns!);
        Assert.Equal(("ok", 1, 0, 1, 1, 2, 1), Numbers(tab["web"]));
        Assert.Equal(("ok", 3, 3, 0, 0, 0, 1), Numbers(tab["proxy"]));
        Assert.Equal(("ok", 0, 0, 0, 1, 1, 0), Numbers(tab["old"]));

        var page = (await List()).SelectMany(v => v.Containers.Select(c => (c.Name, v.Cve, c.State, c.Acknowledged))).Distinct().Order().ToList();
        var lists = new List<(string, string, VulnState, bool)>();
        foreach (var name in tab.Keys)
        {
            var result = (Microsoft.AspNetCore.Http.HttpResults.Ok<HostEndpoints.ContainerVulnListDto>)await HostEndpoints.ContainerVulnerabilities(_host.Id, name, _db, Service(_ => Json("{}")), default);
            lists.AddRange(result.Value!.Items.Select(i => (name, i.Cve, i.State, i.Acknowledged)));
        }

        Assert.Equal(page, lists.Distinct().Order());

        static (string, int, int, int, int, int, int) Numbers(HostEndpoints.ContainerVulnsDto v) => (v.State, v.Count, v.Kev, v.KevNoFix, v.KevNotRelevant, v.NotRelevant, v.Accepted);
    }

    /// <summary>
    /// Nach dem Update weiß der Server erst mit dem nächsten Abgleich, wer ein Paket gebaut hat. Bis dahin bleibt es auf Debian bei dessen
    /// Einstufung, damit weder Nachrichten kommen noch Pläne starten. In Alpine und auf Ubuntu galt sie nie zu Recht.
    /// </summary>
    [Fact]
    public async Task AfterTheUpdate_DebianStaysRated_UntilTheNextScan()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        var site = new Site { Name = "Site" };
        (string Name, string Os, string Version)[] hosts = [("debian", "Debian GNU/Linux 13 (trixie)", "13"), ("pve", "Proxmox VE", "8.3.0 (Debian GNU/Linux 12 (bookworm))"), ("ubuntu", "Ubuntu 24.04.1 LTS", "24.04")];
        db.HostVulnerabilities.AddRange(hosts.Select(h => new HostVulnerability
        {
            Host = new ManagedHost { Site = site, Name = h.Name, Hostname = h.Name, CertificateThumbprint = h.Name, OsFamily = OsFamily.Linux, OsName = h.Os, OsVersion = h.Version },
            CveId = Ssh, Package = "openssh", InstalledVersion = "1", FoundAt = _now,
        }));
        foreach (var ecosystem in new[] { "Debian:12", "Alpine:v3.20" })
        {
            db.ImagePackageSets.Add(new ImagePackageSet { ImageId = ecosystem, Packages = "[]", Ecosystem = ecosystem });
            db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = ecosystem, CveId = Ssh, Package = "openssh", InstalledVersion = "1", FoundAt = _now });
        }

        await db.SaveChangesAsync();
        await migrator.MigrateAsync(db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_FixWatch", StringComparison.Ordinal)).Last());
        await migrator.MigrateAsync();

        Assert.Equal([("debian", true), ("pve", true), ("ubuntu", false)],
            (await db.HostVulnerabilities.AsNoTracking().Select(v => new { v.Host!.Name, v.DebianBuild }).ToListAsync()).Select(v => (v.Name, v.DebianBuild)).OrderBy(v => v.Name == "ubuntu").ThenBy(v => v.Name));
        Assert.Equal(["Debian:12"], await db.ImageVulnerabilities.AsNoTracking().Where(v => v.DebianBuild).Select(v => v.ImageId).ToListAsync());
    }

    [Fact]
    public async Task ExistingChannels_WithKev_GetTheNewEvent()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync();
        db.NotificationChannels.Add(new NotificationChannel { Name = "kev", ProtectedConfig = "x", Events = NotificationEvents.KevDetected });
        db.NotificationChannels.Add(new NotificationChannel { Name = "jobs", ProtectedConfig = "x", Events = NotificationEvents.JobFailed, InstantEvents = NotificationEvents.JobFailed });
        await db.SaveChangesAsync();
        await migrator.MigrateAsync(db.Database.GetMigrations().TakeWhile(m => !m.EndsWith("_FixWatch", StringComparison.Ordinal)).Last());
        await migrator.MigrateAsync();

        var channels = await db.NotificationChannels.AsNoTracking().ToDictionaryAsync(c => c.Name);
        Assert.Equal((NotificationEvents.KevDetected | NotificationEvents.FixAvailable, NotificationChannel.ImportantEvents), (channels["kev"].Events, channels["kev"].InstantEvents));
        Assert.Equal((NotificationEvents.JobFailed, NotificationEvents.JobFailed), (channels["jobs"].Events, channels["jobs"].InstantEvents));
    }

    // --- Hilfen ------------------------------------------------------------------------------------------

    private Task<List<VulnerabilityEndpoints.VulnerabilityDto>> List() => VulnerabilityEndpoints.ListAsync(null, _db, null, default);

    private async Task Watch(double hours = 0)
    {
        await _db.SaveChangesAsync();
        await FixWatch.RunAsync(_db, _notifier, null, _now.AddHours(hours), default);
    }

    private List<Notification> Messages()
    {
        var all = new List<Notification>();
        while (_notifier.Reader.TryRead(out var message))
        {
            all.Add(message);
        }

        return all;
    }

    private ManagedHost Host(string name)
    {
        var host = new ManagedHost
        {
            Site = _site, Name = name, Hostname = name, CertificateThumbprint = name, LastSeenAt = _now, LastScanAt = _now, OsFamily = OsFamily.Linux,
            OsName = "Debian GNU/Linux 13 (trixie)", OsVersion = "13",
        };
        _db.Hosts.Add(host);
        return host;
    }

    private HostVulnerability Open(ManagedHost host, string cve, string package, bool debian = false, string? fixedIn = null)
    {
        var row = new HostVulnerability { Host = host, CveId = cve, Package = package, InstalledVersion = "1", FoundAt = _now, DebianBuild = debian, FixedIn = fixedIn };
        _db.HostVulnerabilities.Add(row);
        return row;
    }

    private void Update(ManagedHost host, string name, string cves) =>
        _db.PendingUpdates.Add(new PendingUpdate { Host = host, Name = name, IsSecurity = true, Cves = cves, IsKev = true, FirstSeenAt = _now });

    private void Installed(string name, string source, string version) =>
        _db.InstalledApps.Add(new InstalledApp { Host = _host, Name = name, Version = version, Source = "dpkg", PackageId = source });

    private ImagePackageSet Scanned(ContainerInfo container)
    {
        var set = new ImagePackageSet { ImageId = container.ImageId!, Packages = "[]", Format = "dpkg" };
        _db.ImagePackageSets.Add(set);
        return set;
    }

    private ContainerInfo Container(string name, string cve, bool debian = false)
    {
        var container = new ContainerInfo
        {
            Host = _host, Name = name, Image = $"{name}:1", State = "running", Reference = $"docker.io/library/{name}:1", ImageId = $"sha256:{name}", LocalDigest = "sha256:old",
            Recreate = RecreateState.Ok,
        };
        _db.Containers.Add(container);
        _db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = container.ImageId, CveId = cve, Package = "libfoo", InstalledVersion = "1", FoundAt = _now, DebianBuild = debian });
        return container;
    }

    private void Image(ContainerInfo container, string cve, bool debian = false, string package = "libfoo") =>
        _db.ImageVulnerabilities.Add(new ImageVulnerability { ImageId = container.ImageId!, CveId = cve, Package = package, InstalledVersion = "1", FoundAt = _now, DebianBuild = debian });

    private void NewImage(ContainerInfo container) =>
        _db.ImageChecks.Add(new ImageCheck { Reference = container.Reference!, RemoteDigest = "sha256:new", CheckedAt = _now });

    private void Rated(string source, string cve) => _db.DebianUrgencies.Add(new DebianCveUrgency { Source = source, CveId = cve, Urgency = "unimportant" });

    private void Kev(params string[] cves) => _db.CveInfos.AddRange(cves.Select(c => new CveInfo { Id = c, IsKev = true, KevName = "Example" }));

    private void Accept(string cve, ManagedHost? host, bool untilFix) =>
        _db.VulnerabilityAcks.Add(new VulnerabilityAck { CveId = cve, Host = host, CreatedBy = "test", CreatedAt = _now, UntilFix = untilFix });

    private CveService Service(Func<string, HttpResponseMessage> respond) =>
        new(null!, new StubFactory(respond), new AIOPatcherOptions(), _notifier, NullLogger<CveService>.Instance);

    private static string DebianRecord(string cve, string package, string? fixedIn, params string[] versions) => $$"""
        { "id": "DEBIAN-{{cve}}", "affected": [ { "package": { "ecosystem": "Debian:13", "name": "{{package}}" },
          "ranges": [ { "type": "ECOSYSTEM", "events": [ { "introduced": "0" }{{(fixedIn is null ? "" : $", {{ \"fixed\": \"{fixedIn}\" }}")}} ] } ],
          "versions": [ {{string.Join(", ", versions.Select(v => $"\"{v}\""))}} ] } ] }
        """;

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class StubFactory(Func<string, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(respond));

        private sealed class Handler(Func<string, HttpResponseMessage> respond) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request.RequestUri!.ToString()));
        }
    }
}
