using System.Runtime.Versioning;
using AIOPatcher.Contracts;
using Microsoft.Win32;

namespace AIOPatcher.Agent.Platforms.Windows;

/// <summary>
/// release.check auf Windows: Welches Release läuft hier, steht ein Feature-Update bereit, und was spräche dagegen?
/// Reiner Lese-Auftrag – Registry, freier Platz und die Liste, die Windows Update ohnehin liefert.
/// <para>
/// Ausgeführt wird das Feature-Update bewusst nicht: Es startet den Host während des Vorgangs mehrmals selbst neu
/// und läuft über eine Stunde. Das Dashboard zeigt es an, gestartet wird es auf dem Host.
/// </para>
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsRelease
{
    private const string CurrentVersion = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion";
    private const string UpdatePolicy = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";

    /// <summary>
    /// Der Bericht und der Satz dazu: Der Satz landet als Zusammenfassung am Auftrag, und er muss von hier kommen –
    /// die Linux-Fassung würde „kein Upgrade-Weg bekannt“ sagen, obwohl der Weg (Windows Update) ja bekannt ist.
    /// </summary>
    public static async Task<(ReleaseReadinessReport Report, string Summary)> CollectAsync(Action<string> log, CancellationToken ct)
    {
        var errors = new List<string>();
        using var cv = Registry.LocalMachine.OpenSubKey(CurrentVersion);
        var product = cv?.GetValue("ProductName") as string ?? "Windows";
        var release = cv?.GetValue("DisplayVersion") as string ?? cv?.GetValue("ReleaseId") as string;
        var build = cv?.GetValue("CurrentBuild") as string ?? Environment.OSVersion.Version.Build.ToString();
        var buildWithPatch = cv?.GetValue("UBR") is int ubr ? $"{build}.{ubr}" : build;
        var server = cv?.GetValue("InstallationType") as string is { } type && type.StartsWith("Server", StringComparison.OrdinalIgnoreCase);

        // Derselbe Registry-Fehler wie im Inventar: Windows 11 trägt "Windows 10 ..." als ProductName.
        if (product.StartsWith("Windows 10", StringComparison.Ordinal) && int.TryParse(build, out var number) && number >= 22000)
        {
            product = "Windows 11" + product["Windows 10".Length..];
        }

        using var policy = Registry.LocalMachine.OpenSubKey(UpdatePolicy);
        var pinnedTo = policy?.GetValue("TargetReleaseVersion") is 1 ? policy.GetValue("TargetReleaseVersionInfo") as string : null;
        var blocked = policy?.GetValue("DisableOSUpgrade") is 1;
        using var au = Registry.LocalMachine.OpenSubKey($@"{UpdatePolicy}\AU");
        var wsus = au?.GetValue("UseWUServer") is 1 && policy?.GetValue("WUServer") is string { Length: > 0 };

        log($"[agent] Checking the Windows release: {product} {release} (build {buildWithPatch}), {(server ? "server" : "client")}.");

        string? offered = null;
        try
        {
            var upgrades = await WindowsUpdateApi.SearchUpgradesAsync().WaitAsync(ct);
            offered = upgrades.Count > 0 ? upgrades[0].Title : null;
            foreach (var upgrade in upgrades)
            {
                log($"[agent] Windows Update offers: {upgrade.Title}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Dienst aus, kein Netz, WSUS nicht erreichbar: Der Rest des Berichts bleibt trotzdem nützlich.
            errors.Add($"Windows Update could not be asked: {ex.Message}");
            log($"[agent] Windows Update could not be asked: {ex.Message}");
        }

        var facts = new WindowsReleaseFacts(product, release, buildWithPatch, server, offered, pinnedTo, blocked, wsus,
            WindowsInventory.IsRebootPending(), FreeGb(errors), errors);
        var summary = facts.Summarize();
        log($"[agent] {summary}");
        return (facts.Evaluate(DateTime.UtcNow), summary);
    }

    /// <summary>Freier Platz auf dem Laufwerk, auf dem Windows liegt; negativ = nicht zu lesen.</summary>
    private static double FreeGb(List<string> errors)
    {
        try
        {
            var root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
            return root is null ? -1 : new DriveInfo(root).AvailableFreeSpace / 1024d / 1024 / 1024;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            errors.Add($"Free space on the system drive could not be read: {ex.Message}");
            return -1;
        }
    }
}
