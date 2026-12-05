using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using AIOPatcher.Agent.Inventory;
using AIOPatcher.Agent.Jobs;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Patcht über apt. Proxmox VE/PBS verlangen dist-upgrade (nie nur "upgrade"), deshalb ist "alles" immer dist-upgrade.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed partial class AptPatcher : IPatchPlatform
{
    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UpgradeTimeout = TimeSpan.FromHours(2);

    // Konfigurationsdateien nie interaktiv: bestehende Konfiguration behalten, neue Defaults nur wo unverändert.
    private static readonly string[] NonInteractive =
    [
        "-y",
        "-o", "DPkg::Lock::Timeout=600",
        "-o", "Dpkg::Options::=--force-confdef",
        "-o", "Dpkg::Options::=--force-confold",
    ];

    [GeneratedRegex(@"^\d+ upgraded, \d+ newly installed, \d+ to remove")]
    private static partial Regex SummaryLine();

    public async Task<PatchOutcome> PatchAsync(PatchScope scope, IReadOnlyList<string> holds, PatchOptions options, Action<string> log, CancellationToken ct)
    {
        var fixBrokenSources = options.FixBrokenSources;
        var (updateExit, check, updateProblems) = await UpdateListsAsync(log, ct);
        var note = "";

        // Dauerhaft kaputte Fremdquellen (z. B. eingestelltes Repo) deaktivieren und die Listen neu laden
        var fixable = AptSources.Classify(check.Broken).Where(b => b.Fixable && b.File is not null).ToList();
        if (fixable.Count > 0 && !fixBrokenSources)
        {
            log("[agent] Broken package sources are not disabled automatically (switch in the dashboard or policy allowSourceFixes).");
        }
        else if (fixable.Count > 0)
        {
            var disabled = new List<string>();
            foreach (var change in AptSources.DisableBroken(fixable))
            {
                if (change.MovedTo is { } moved)
                {
                    log($"[agent] Disabled broken package source file {change.File} (moved to {moved}; to restore: mv {moved} {change.File}).");
                }
                else
                {
                    var what = change.Sources.Count == 1 ? "entry" : "entries";
                    log($"[agent] Commented out the broken {what} {string.Join(", ", change.Sources)} in {change.File} " +
                        $"(backup: {change.Backup}; to restore: cp {change.Backup} {change.File}).");
                }

                disabled.AddRange(change.Sources);
            }

            if (disabled.Count > 0)
            {
                note = $" Disabled broken package source(s): {string.Join(", ", disabled)} (backup in {AptSources.BackupDirectory}).";
                (updateExit, check, updateProblems) = await UpdateListsAsync(log, ct);
            }
        }

        if (!check.CanContinue)
        {
            return new PatchOutcome(false, $"apt-get update failed (exit {updateExit}).{updateProblems}{note}");
        }

        // Übrige kaputte Quellen: trotzdem patchen (die anderen Quellen sind aktuell), aber deutlich melden
        var warning = note + (check.Broken.Count == 0 ? "" : $" Warning: package source not reachable: {string.Join("; ", check.BrokenSources)}.");
        if (check.Broken.Count > 0)
        {
            log($"[agent] Warning: package source not reachable: {string.Join("; ", check.BrokenSources)}. Continuing with the other sources.");
        }

        string[] args;
        if (scope == PatchScope.Security || holds.Count > 0)
        {
            // Mit zurückgehaltenen Paketen gibt es kein "dist-upgrade außer X": stattdessen die Paketliste explizit
            // aktualisieren. Neue Abhängigkeiten (z. B. ein neuer Kernel) zieht apt dabei selbst mit.
            var simulation = await ProcessRunner.RunAsync("apt-get", ["-s", "-o", "Debug::NoLocking=1", "dist-upgrade"], UpdateTimeout, ct);
            var candidates = AptOutputParser.Parse(simulation.StandardOutput)
                .Where(u => (scope == PatchScope.All || u.IsSecurity) && u.CurrentVersion is not null) // nur Upgrades installierter Pakete
                .Select(u => u.Name)
                .Distinct()
                .ToList();

            var held = candidates.Where(p => HoldPatterns.IsHeld(holds, p)).ToList();
            if (held.Count > 0)
            {
                log($"[agent] Held back: {string.Join(", ", held)}");
            }

            var packages = candidates.Except(held).ToArray();
            if (packages.Length == 0)
            {
                var none = scope == PatchScope.Security ? "No pending security updates." : "No pending updates.";
                log($"[agent] {none}");
                var kernels = options.RemoveOldKernels ? await RemoveOldKernelsAsync(log, ct) : "";
                return new PatchOutcome(true, (held.Count > 0 ? $"{none} {held.Count} held back." : none) + warning + kernels);
            }

            log($"[agent] {packages.Length} {(scope == PatchScope.Security ? "security " : "")}updates: {string.Join(", ", packages)}");
            args = [.. NonInteractive, "install", "--only-upgrade", .. packages];
        }
        else
        {
            args = [.. NonInteractive, "dist-upgrade"];
        }

        log($"$ apt-get {string.Join(' ', args)}");
        string? summary = null;
        var problems = new List<string>();
        var exit = await RunPrivilegedAsync("apt-get", args, UpgradeTimeout, line =>
        {
            log(line);
            if (SummaryLine().IsMatch(line))
            {
                summary = line.TrimEnd('.');
            }
            else if (AptUpdateCheck.IsProblem(line))
            {
                problems.Add(line);
            }
        }, ct);

        if (exit != 0)
        {
            // Der Grund gehört in die Zusammenfassung: sie steht im Dashboard und in der Benachrichtigung.
            var why = AptUpdateCheck.ProblemSummary(problems);
            return new PatchOutcome(false, $"apt-get exited with code {exit}.{(why.Length == 0 ? " See the log for details." : why)}");
        }

        // Erst nach den Updates: dann steht der neue Kernel schon installiert da und bleibt als "neuester" erhalten.
        var removed = options.RemoveOldKernels ? await RemoveOldKernelsAsync(log, ct) : "";
        return new PatchOutcome(true, (summary ?? "Updates installed.") + warning + removed);
    }

    /// <summary>
    /// Alte Kernel entfernen: laufender und neuester bleiben, der Rest wird gepurgt. Vorher simulieren und abbrechen,
    /// sobald apt etwas anderes als alte Kernelpakete anfassen würde. Scheitert das, bleibt der Patch-Job erfolgreich
    /// (die Updates sind installiert) – der Grund steht im Log und in der Zusammenfassung.
    /// </summary>
    private static async Task<string> RemoveOldKernelsAsync(Action<string> log, CancellationToken ct)
    {
        log("[agent] Removing old kernels (the running and the newest kernel are always kept).");
        var query = await ProcessRunner.RunAsync("dpkg-query",
            ["-W", "-f=${db:Status-Abbrev}\t${Package}\t${Installed-Size}\n"], UpdateTimeout, ct);
        if (!query.Success)
        {
            return Skip("the installed packages could not be listed (dpkg-query).");
        }

        var running = ReadRunningKernel();
        var plan = AptKernelCleanup.Plan(AptKernelCleanup.ParseInstalled(query.StandardOutput), running);
        if (plan.Reason is { } reason)
        {
            return Skip(reason);
        }

        if (plan.Remove.Count == 0)
        {
            log($"[agent] No old kernels to remove (installed: {string.Join(", ", plan.KeptAbis)}).");
            return " No old kernels to remove.";
        }

        var packages = plan.Remove.Select(p => p.Name).ToArray();
        log($"[agent] Running kernel {running}, keeping {string.Join(" and ", plan.KeptAbis)}; " +
            $"removing {plan.RemovedAbis.Count} old kernel(s): {string.Join(", ", plan.RemovedAbis)}.");
        log($"[agent] {packages.Length} package(s): {string.Join(", ", packages)}");

        var simulation = await ProcessRunner.RunAsync("apt-get", ["-s", "-o", "Debug::NoLocking=1", "purge", .. packages], UpdateTimeout, ct);
        if (!simulation.Success)
        {
            return Skip($"the simulation failed (apt-get -s purge, exit {simulation.ExitCode}).");
        }

        if (AptKernelCleanup.CheckSimulation(plan, simulation.StandardOutput) is { } conflict)
        {
            return Skip(conflict);
        }

        string[] args = [.. NonInteractive, "purge", .. packages];
        log($"$ apt-get {string.Join(' ', args)}");
        var exit = await RunPrivilegedAsync("apt-get", args, UpgradeTimeout, log, ct);
        if (exit != 0)
        {
            return Skip($"apt-get purge exited with code {exit}.");
        }

        var freed = AptKernelCleanup.FormatSize(plan.FreedKb);
        log($"[agent] {packages.Length} old kernel package(s) removed, {freed} freed.");
        return $" Removed {plan.RemovedAbis.Count} old kernel(s), {packages.Length} package(s), {freed} freed.";

        string Skip(string why)
        {
            log($"[agent] Old kernels not removed: {why}");
            return $" Old kernels not removed: {why}";
        }
    }

    /// <summary>
    /// Aufräumen nach einem Release-Upgrade: Erst das, was das alte Release zurückgelassen hat
    /// (<c>apt-get --purge autoremove</c>), dann die alten Kernel. Vor dem Entfernen wird simuliert und abgebrochen,
    /// sobald etwas dabei ist, das bleiben muss (siehe <see cref="AptCleanup"/>) – lieber nichts aufräumen als einen
    /// Host, der nicht mehr hochkommt oder nicht mehr erreichbar ist.
    /// </summary>
    public async Task<PatchOutcome> CleanupAsync(Action<string> log, CancellationToken ct)
    {
        log("[agent] Cleaning up what the upgrade left behind.");
        var simulation = await ProcessRunner.RunAsync("apt-get", ["-s", "-o", "Debug::NoLocking=1", "--purge", "autoremove"], UpdateTimeout, ct);
        if (!simulation.Success)
        {
            return new PatchOutcome(false, $"apt-get -s --purge autoremove failed (exit {simulation.ExitCode}); nothing was removed.");
        }

        var changes = ReleasePreviewOutput.Parse(simulation.StandardOutput);
        var removed = "";
        if (changes.RemovedPackages.Count == 0)
        {
            log("[agent] No leftover packages: nothing to remove.");
            removed = "No leftover packages.";
        }
        else if (AptCleanup.Problem(simulation.StandardOutput, AptKernelCleanup.AbiOfRelease(ReadRunningKernel())) is { } problem)
        {
            log($"[agent] Leftover packages not removed: {problem}");
            return new PatchOutcome(false, $"Leftover packages not removed: {problem} Nothing was changed; \"apt --purge autoremove\" on the host shows the same list.");
        }
        else
        {
            var freed = changes.DiskBytes < 0 ? AptKernelCleanup.FormatSize(-changes.DiskBytes / 1024) : null;
            log($"[agent] {changes.RemovedPackages.Count} package(s): {string.Join(", ", changes.RemovedPackages.Take(30))}" +
                (changes.RemovedPackages.Count > 30 ? " …" : ""));
            string[] args = [.. NonInteractive, "--purge", "autoremove"];
            log($"$ apt-get {string.Join(' ', args)}");
            var exit = await RunPrivilegedAsync("apt-get", args, UpgradeTimeout, log, ct);
            if (exit != 0)
            {
                return new PatchOutcome(false, $"apt-get --purge autoremove exited with code {exit}. See the log; the old kernels were left alone.");
            }

            removed = $"Removed {changes.RemovedPackages.Count} leftover package(s){(freed is null ? "" : $", {freed} freed")}.";
        }

        return new PatchOutcome(true, removed + await RemoveOldKernelsAsync(log, ct));
    }

    /// <summary>Laufender Kernel wie "uname -r" (dieselbe Quelle wie die Inventur).</summary>
    private static string? ReadRunningKernel() =>
        File.Exists("/proc/sys/kernel/osrelease") ? File.ReadLines("/proc/sys/kernel/osrelease").FirstOrDefault()?.Trim() : null;

    private static async Task<(int Exit, AptUpdateCheck.Result Check, string Problems)> UpdateListsAsync(Action<string> log, CancellationToken ct)
    {
        log("$ apt-get update");
        var lines = new List<string>();
        var exit = await RunPrivilegedAsync("apt-get", ["update"], UpdateTimeout, line =>
        {
            log(line);
            lines.Add(line);
        }, ct);
        return (exit, AptUpdateCheck.Analyze(exit, lines), AptUpdateCheck.ProblemSummary(lines));
    }

    public async Task<bool> RequestRebootAsync(Action<string> log, CancellationToken ct)
    {
        // +1 Minute: Zeit, um Log und Ergebnis-Datei sauber abzuschließen. Angemeldete Nutzer bekommen eine Meldung.
        log("$ shutdown -r +1");
        var exit = await RunPrivilegedAsync("shutdown", ["-r", "+1", "AIOPatcher: reboot after patch job"], TimeSpan.FromSeconds(30), log, ct);
        return exit == 0;
    }

    /// <summary>Sofort neu starten, Sperren angemeldeter Sitzungen (Inhibitoren) ignorieren.</summary>
    public async Task<bool> ForceRebootNowAsync(Action<string> log, CancellationToken ct)
    {
        log("$ systemctl reboot -i");
        var exit = await RunPrivilegedAsync("systemctl", ["reboot", "-i"], TimeSpan.FromSeconds(30), log, ct);
        return exit == 0;
    }

    private static Task<int> RunPrivilegedAsync(string command, string[] args, TimeSpan timeout, Action<string> onLine, CancellationToken ct) =>
        Environment.IsPrivilegedProcess
            ? ProcessRunner.RunStreamingAsync(command, args, timeout, onLine, ct)
            : ProcessRunner.RunStreamingAsync("sudo", ["-n", command, .. args], timeout, onLine, ct);
}
