using System.Runtime.Versioning;
using AIOPatcher.Agent.Inventory;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Was nach einem Release-Upgrade noch zu tun ist. Das Upgrade selbst endete bisher mit "fertig, ein Neustart ist
/// nötig" – was es auf dem Host hinterlassen hat, musste jemand von Hand nachsehen. Dieser Nachlauf schaut genau
/// dort hin, wo nach einem Release-Wechsel erfahrungsgemäß etwas liegen bleibt:
/// <list type="bullet">
/// <item>halb konfigurierte Pakete (dpkg --audit),</item>
/// <item>Dienste, die den Wechsel nicht überlebt haben (systemctl, nur selbst startende),</item>
/// <item>neue Konfigurationsdateien, die daneben liegen (.dpkg-dist/.dpkg-new/.ucf-dist),</item>
/// <item>Pakete, die das alte Release zurücklässt (apt-get -s --purge autoremove).</item>
/// </list>
/// Er liest nur – aufgeräumt und neu gestartet wird weiter nur auf Ansage. Das Ergebnis steht in der Zusammenfassung
/// des Auftrags (und damit in der Benachrichtigung) und ausführlich im Log.
/// </summary>
[UnsupportedOSPlatform("windows")]
public static class PostUpgradeCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(2);

    public static async Task<PostUpgradeReport> RunAsync(Action<string> log, CancellationToken ct)
    {
        log("[agent] Looking at what the upgrade left behind (read-only).");
        var errors = new List<string>();

        var broken = new List<string>();
        if (await TryRunAsync("dpkg", ["--audit"], ct) is { } audit)
        {
            broken = ReleaseReadiness.ParseAudit(audit.StandardOutput);
        }
        else
        {
            errors.Add("dpkg --audit could not be run: half-configured packages were not checked.");
        }

        var failed = new List<string>();
        try
        {
            failed = [.. (await RunningServicesCollector.CollectAsync(ct)).StoppedServices ?? []];
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException)
        {
            errors.Add($"Failed services were not checked: {ex.Message}");
        }

        var leftovers = new List<string>();
        if (await TryRunPrivilegedAsync("find", FindArguments, ct) is { } find)
        {
            leftovers = find.StandardOutput
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Order(StringComparer.Ordinal)
                .ToList();
        }
        else
        {
            errors.Add("find could not be run: leftover configuration files were not checked.");
        }

        var removable = new List<string>();
        long freed = 0;
        if (await TryRunPrivilegedAsync("apt-get", ["-s", "-o", "Debug::NoLocking=1", "--purge", "autoremove"], ct) is { } simulation)
        {
            var changes = ReleasePreviewOutput.Parse(simulation.StandardOutput);
            removable = [.. changes.RemovedPackages];
            freed = changes.DiskBytes < 0 ? -changes.DiskBytes : 0;
        }
        else
        {
            errors.Add("apt-get -s --purge autoremove could not be run: leftover packages were not checked.");
        }

        var result = new PostUpgradeReport(broken, failed, leftovers, removable, freed,
            RebootDetector.IsRebootRequired(ReadRunningKernel()), errors);
        Report(result, log);
        return result;
    }

    private static void Report(PostUpgradeReport result, Action<string> log)
    {
        if (result.Clean && result.Removable.Count == 0)
        {
            log("[agent] Nothing left behind: no half-configured packages, no failed services, no leftover config files.");
        }

        foreach (var package in result.Broken)
        {
            log($"[agent] Half-configured: {package}");
        }

        foreach (var service in result.FailedServices)
        {
            log($"[agent] Failed service: {service}");
        }

        foreach (var file in result.ConfigLeftovers)
        {
            log($"[agent] New config file next to yours: {file}");
        }

        if (result.Removable.Count > 0)
        {
            log($"[agent] {result.Removable.Count} package(s) would go with \"apt --purge autoremove\"" +
                $"{(result.RemovableBytes > 0 ? $" ({Size(result.RemovableBytes)} freed)" : "")}: {string.Join(", ", result.Removable.Take(30))}" +
                (result.Removable.Count > 30 ? " …" : ""));
        }

        foreach (var error in result.Errors)
        {
            log($"[agent] Not checked: {error}");
        }
    }

    /// <summary>
    /// Neue Konfigurationsdateien unter /etc. dpkg legt sie daneben, wenn die eigene Datei geändert wurde: Beim
    /// Release-Wechsel kommen so gut und gern ein Dutzend zusammen, und sie fallen niemandem auf.
    /// </summary>
    private static string[] FindArguments =>
    [
        "/etc", "-maxdepth", "6", "-type", "f",
        "(", "-name", "*.dpkg-dist", "-o", "-name", "*.dpkg-new", "-o", "-name", "*.ucf-dist", ")",
        "-print",
    ];

    private static string? ReadRunningKernel() =>
        File.Exists("/proc/sys/kernel/osrelease") ? File.ReadLines("/proc/sys/kernel/osrelease").FirstOrDefault()?.Trim() : null;

    private static string Size(long bytes) => PostUpgradeReport.Size(bytes);

    private static async Task<ProcessResult?> TryRunAsync(string file, string[] args, CancellationToken ct)
    {
        try
        {
            return await ProcessRunner.RunAsync(file, args, Timeout, ct);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or TimeoutException or InvalidOperationException)
        {
            return null;
        }
    }

    private static Task<ProcessResult?> TryRunPrivilegedAsync(string file, string[] args, CancellationToken ct) =>
        Environment.IsPrivilegedProcess
            ? TryRunAsync(file, args, ct)
            : TryRunAsync("sudo", ["-n", file, .. args], ct);
}
