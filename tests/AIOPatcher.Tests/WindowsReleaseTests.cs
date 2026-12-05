using AIOPatcher.Agent.Platforms.Windows;
using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>
/// Der Windows-Release-Check: Welches Feature-Update steht an, und was spricht dagegen? Geprüft wird die Bewertung
/// ohne Windows und ohne Windows-Update-Dienst – erhoben wird sie auf dem Host (<see cref="WindowsRelease"/>).
/// </summary>
public sealed class WindowsReleaseTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);

    private static WindowsReleaseFacts Facts(
        string product = "Windows 11 Pro",
        string? release = "23H2",
        string? offered = null,
        bool server = false,
        string? pinnedTo = null,
        bool upgradesBlocked = false,
        bool wsus = false,
        bool rebootPending = false,
        double freeGb = 120,
        params string[] errors) =>
        new(product, release, "22631.4460", server, offered, pinnedTo, upgradesBlocked, wsus, rebootPending, freeGb, errors);

    // --- Titel von Windows Update -------------------------------------------------------------------

    [Theory]
    [InlineData("Windows 11, version 24H2", "Windows 11 24H2")]
    [InlineData("Upgrade to Windows 11 (business editions), version 24H2, en-us", "Windows 11 24H2")]
    [InlineData("Feature update to Windows 11, version 25H2", "Windows 11 25H2")]
    [InlineData("Windows Server 2025", "Windows Server 2025")]
    [InlineData("Feature-Update für Windows 10, Version 22H2", "Windows 10 22H2")]
    [InlineData("Version 24H2 für Clients", "24H2")]
    public void TargetName_TakesProductAndRelease(string title, string expected)
    {
        Assert.Equal(expected, WindowsReleaseFacts.TargetName(title));
    }

    [Fact]
    public void TargetName_FallsBackToTheTitle_Shortened()
    {
        Assert.Equal("Irgendein Update", WindowsReleaseFacts.TargetName("  Irgendein Update  "));
        Assert.EndsWith("…", WindowsReleaseFacts.TargetName(new string('x', 80)));
    }

    // --- Bewertung ----------------------------------------------------------------------------------

    [Fact]
    public void Evaluate_OfferedFeatureUpdate_IsTheNextRelease()
    {
        var report = Facts(offered: "Windows 11, version 24H2").Evaluate(Now);

        Assert.Equal(DistroSupport.WindowsId, report.DistroId);
        Assert.Equal("23H2", report.Codename);
        Assert.Equal("22631.4460", report.VersionId);
        Assert.Equal("Windows 11 24H2", report.TargetName);
        Assert.Equal(ReleaseReadinessReport.Methods.Windows, report.Method);
        Assert.True(report.UpgradeAvailable);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public void Evaluate_NothingOffered_IsNoNextRelease()
    {
        var report = Facts().Evaluate(Now);

        Assert.Null(report.TargetName);
        Assert.Equal(ReleaseReadinessReport.Methods.None, report.Method);
        Assert.False(report.UpgradeAvailable);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public void Evaluate_PendingRebootBlocksTheOfferedUpdate_ButIsNoFindingWithoutOne()
    {
        var report = Facts(offered: "Windows 11, version 24H2", rebootPending: true).Evaluate(Now);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(ReadinessCodes.RebootPending, finding.Code);
        Assert.Equal(ReadinessSeverity.Blocker, finding.Severity);
        Assert.Equal(1, report.Blockers);

        // Steht kein Feature-Update an, blockiert der Neustart nichts: Dass einer aussteht, sagt der Host woanders.
        Assert.Empty(Facts(rebootPending: true).Evaluate(Now).Findings);
    }

    [Fact]
    public void Evaluate_LittleSpace_BlocksOnlyWhenThereIsSomethingToInstall()
    {
        // Mit Angebot: So würde es scheitern.
        var blocked = Facts(offered: "Windows 11, version 24H2", freeGb: 8.5).Evaluate(Now);
        var blocker = Assert.Single(blocked.Findings);
        Assert.Equal(ReadinessCodes.DiskRoot, blocker.Code);
        Assert.Equal(ReadinessSeverity.Blocker, blocker.Severity);
        Assert.Contains("8.5 GB free", blocker.Detail); // immer mit Punkt, egal welche Sprache der Host hat
        Assert.Contains("25 GB", blocker.Detail);

        // Ohne Angebot ist es nur ein Hinweis fürs nächste Mal.
        var note = Assert.Single(Facts(freeGb: 8.5).Evaluate(Now).Findings);
        Assert.Equal(ReadinessSeverity.Warning, note.Severity);

        // Platz nicht lesbar (-1): kein Befund aus der Luft.
        Assert.Empty(Facts(freeGb: -1).Evaluate(Now).Findings);
    }

    [Fact]
    public void Evaluate_SaysWhyNothingIsOffered()
    {
        var pinned = Assert.Single(Facts(pinnedTo: "23H2").Evaluate(Now).Findings);
        Assert.Equal(ReadinessCodes.FeatureUpdateBlocked, pinned.Code);
        Assert.Equal(ReadinessSeverity.Info, pinned.Severity);
        Assert.Contains("23H2", pinned.Detail);

        var forbidden = Assert.Single(Facts(upgradesBlocked: true).Evaluate(Now).Findings);
        Assert.Equal(ReadinessCodes.FeatureUpdateBlocked, forbidden.Code);
        Assert.Contains("DisableOSUpgrade", forbidden.Detail);

        var wsus = Assert.Single(Facts(wsus: true).Evaluate(Now).Findings);
        Assert.Equal(ReadinessCodes.FeatureUpdateBlocked, wsus.Code);
        Assert.Contains("approved", wsus.Detail);

        // Steht etwas im Angebot, braucht niemand eine Erklärung dafür, dass nichts im Angebot steht.
        Assert.Empty(Facts(offered: "Windows 11, version 24H2", pinnedTo: "23H2").Evaluate(Now).Findings);
    }

    [Fact]
    public void Evaluate_WindowsServerNeedsInstallationMedia()
    {
        var report = Facts("Windows Server 2022 Standard", release: "21H2", server: true).Evaluate(Now);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(ReadinessCodes.MediaRequired, finding.Code);
        Assert.Equal(ReadinessSeverity.Info, finding.Severity);
        Assert.Null(report.TargetName);

        // Ein WSUS ist bei Server kein Grund: Über Windows Update käme ohnehin kein Release-Wechsel.
        Assert.Single(Facts("Windows Server 2022 Standard", server: true, wsus: true).Evaluate(Now).Findings);
    }

    [Fact]
    public void Evaluate_CarriesWhatCouldNotBeChecked()
    {
        var report = Facts(errors: "Windows Update could not be asked: service is disabled").Evaluate(Now);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(ReadinessCodes.CheckFailed, finding.Code);
        Assert.Contains("service is disabled", finding.Detail);
    }

    [Fact]
    public void Summarize_SaysWhereTheHostStands_AndWhoStartsTheUpgrade()
    {
        Assert.Contains("no feature update offered", Facts().Summarize());

        var summary = Facts(offered: "Windows 11, version 24H2").Summarize();
        Assert.Contains("Windows 11 Pro 23H2 (build 22631.4460)", summary);
        Assert.Contains("Windows 11 24H2", summary);
        Assert.Contains("does not run feature updates", summary);
    }
}
