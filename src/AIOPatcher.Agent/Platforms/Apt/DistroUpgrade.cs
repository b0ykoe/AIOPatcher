using System.Runtime.Versioning;
using AIOPatcher.Agent.Inventory;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Das Distributions-Upgrade auf das nächste Release wirklich ausführen (release.upgrade): Ubuntu über
/// do-release-upgrade, Debian über den dokumentierten Weg (eigene Paketquellen auf den neuen Codenamen, apt-get
/// update, minimal upgrade, full-upgrade). Proxmox hat seinen eigenen Pfad und bleibt ausgenommen.
///
/// Das ist die einzige Aktion des Agents, nach der ein Host gar nicht mehr hochkommen kann. Deshalb gilt hier mehr
/// als sonst:
/// <list type="bullet">
/// <item>policy.json "allowReleaseUpgrade" muss auf dem Host selbst gesetzt sein,</item>
/// <item>der Agent prüft unmittelbar vorher noch einmal selbst (<see cref="ReleaseReadinessCheck"/>) und lehnt ab,
/// sobald ein Blocker übrig ist oder das Ziel nicht mehr dem entspricht, was das Dashboard erwartet,</item>
/// <item>Quellen schreibt er nur um, wo die Adresse der Distribution gehört, mit Sicherung je Datei, und er bricht
/// ab, wenn danach noch eine Quelle auf das alte Release zeigt,</item>
/// <item>er startet den Host nicht neu: das entscheidet danach jemand selbst.</item>
/// </list>
/// Den Snapshot davor legt der Server an; ohne ihn gibt es den Auftrag nicht.
/// </summary>
[UnsupportedOSPlatform("windows")]
public static class DistroUpgrade
{
    private static readonly TimeSpan Short = TimeSpan.FromMinutes(10);

    /// <summary>Ein Release-Upgrade läuft auf einem kleinen Server gut eine Stunde; mit langsamem Netz länger.</summary>
    private static readonly TimeSpan Long = TimeSpan.FromHours(4);

    private static readonly string[] NonInteractive =
    [
        "-y",
        "-o", "DPkg::Lock::Timeout=600",
        "-o", "Dpkg::Options::=--force-confdef",
        "-o", "Dpkg::Options::=--force-confold",
    ];

    public static async Task<(JobOutcome Outcome, string Summary)> RunAsync(ReleaseUpgradeRequest request, AgentPolicy policy, Action<string> log, CancellationToken ct)
    {
        if (!policy.AllowReleaseUpgrade)
        {
            return Reject(log, "Local policy forbids release upgrades (allowReleaseUpgrade: false). " +
                                "To allow it on this host: sudo aiopatcher-agent policy set allowReleaseUpgrade true");
        }

        if (!ReleaseReadinessCheck.Available)
        {
            return Reject(log, "This host has no apt: AIOPatcher does not know a release upgrade path for it.");
        }

        // Der gespeicherte Stand im Dashboard kann alt sein: unmittelbar vor dem Eingriff noch einmal selbst prüfen.
        log("[agent] Checking again whether the release upgrade can go ahead.");
        var prerelease = ReleaseChannels.Normalize(request.Channel) == ReleaseChannels.Prerelease;
        var report = await ReleaseReadinessCheck.CollectAsync(log, prerelease, ct);

        if (Mismatch(request, report) is { } mismatch)
        {
            return Reject(log, mismatch);
        }

        var blockers = report.Findings.Where(f => f.Severity == ReadinessSeverity.Blocker).ToList();
        if (blockers.Count > 0)
        {
            return Reject(log, $"{blockers.Count} blocker(s) in the way: " +
                                string.Join(", ", blockers.Select(b => b.Detail is null ? b.Code : $"{b.Code} ({b.Detail})")));
        }

        var target = report.TargetName!;
        log($"[agent] Upgrading from {report.Codename ?? report.VersionId ?? "?"} to {target} using {report.Method}. " +
            "This takes a while and the host is not rebooted afterwards.");

        return report.Method switch
        {
            ReleaseReadinessReport.Methods.DoReleaseUpgrade => await UbuntuAsync(target, report.TargetIsPrerelease, log, ct),
            ReleaseReadinessReport.Methods.Apt => await DebianAsync(report.Codename, target, log, ct),
            _ => Reject(log, $"No release upgrade path for this host ({report.Method})."),
        };
    }

    /// <summary>Weicht der Host von dem ab, was das Dashboard erwartet? Dann lieber gar nichts tun.</summary>
    private static string? Mismatch(ReleaseUpgradeRequest request, ReleaseReadinessReport report)
    {
        if (!report.UpgradeAvailable || report.TargetName is null)
        {
            return "The host sees no next release any more (already upgraded, or the channel changed).";
        }

        if (request.TargetName is { Length: > 0 } expected && !expected.Equals(report.TargetName, StringComparison.OrdinalIgnoreCase))
        {
            return $"The next release changed since the dashboard asked: it expected {expected}, the host now sees {report.TargetName}.";
        }

        if (request.Method is { Length: > 0 } method && method != ReleaseReadinessReport.Methods.None && method != report.Method)
        {
            return $"The upgrade path changed since the dashboard asked: it expected {method}, the host now uses {report.Method}.";
        }

        return null;
    }

    /// <summary>Ubuntu: das Werkzeug der Distribution macht alles selbst, ohne Rückfragen.</summary>
    private static async Task<(JobOutcome, string)> UbuntuAsync(string target, bool prerelease, Action<string> log, CancellationToken ct)
    {
        string[] args = ["-f", "DistUpgradeViewNonInteractive", .. prerelease ? new[] { "-d" } : []];
        log($"$ do-release-upgrade {string.Join(' ', args)}");
        var exit = await RunAsync("do-release-upgrade", args, Long, log, ct);
        return exit == 0
            ? (JobOutcome.Succeeded, $"Upgraded to {target}. A reboot is required; AIOPatcher does not reboot after a release upgrade."
                                     + await AfterwardsAsync(log, ct))
            : (JobOutcome.Failed, $"do-release-upgrade exited with code {exit}. The host may be half upgraded: check the log, " +
                                  "then finish it on the host or go back to the snapshot.");
    }

    /// <summary>
    /// Der Nachlauf nach einem geglückten Upgrade (siehe <see cref="PostUpgradeCheck"/>): Er sagt in der
    /// Zusammenfassung, was liegen geblieben ist. Scheitert er, ist das Upgrade trotzdem durch – der Auftrag darf
    /// daran nicht hängen.
    /// </summary>
    private static async Task<string> AfterwardsAsync(Action<string> log, CancellationToken ct)
    {
        try
        {
            return (await PostUpgradeCheck.RunAsync(log, ct)).Summarize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
        {
            log($"[agent] The follow-up check could not be completed: {ex.Message}");
            return "";
        }
    }

    /// <summary>
    /// Debian: eigene Quellen auf den neuen Codenamen, Listen neu laden, erst das minimale Upgrade (ohne neue Pakete),
    /// dann das vollständige. Genau die Reihenfolge der Release Notes.
    /// </summary>
    private static async Task<(JobOutcome, string)> DebianAsync(string? codename, string target, Action<string> log, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(codename))
        {
            return Reject(log, "The host does not report a codename (VERSION_CODENAME): the package sources cannot be rewritten safely.");
        }

        var rewritten = RewriteSources(codename, target, log);

        // Zeigt danach noch eine Quelle auf das alte Release, würde das Upgrade halb passieren: lieber vorher abbrechen.
        if (StillPointingAt(codename) is { Count: > 0 } left)
        {
            Restore(rewritten, log);
            return Reject(log, $"These package sources still point at {codename}: {string.Join("; ", left)}. " +
                                "AIOPatcher only rewrites Debian's own sources; fix or disable the others, then start the upgrade again.");
        }

        if (rewritten.Count == 0)
        {
            log($"[agent] No source file needed rewriting (suites such as \"stable\" follow the release on their own).");
        }

        log("$ apt-get update");
        var lines = new List<string>();
        var updateExit = await RunAsync("apt-get", ["update"], Short, line =>
        {
            log(line);
            lines.Add(line);
        }, ct);
        if (!AptUpdateCheck.Analyze(updateExit, lines).CanContinue)
        {
            Restore(rewritten, log);
            return (JobOutcome.Failed, $"apt-get update failed after switching the sources to {target} (exit {updateExit}); " +
                                       "the old sources are back in place and nothing was upgraded.");
        }

        // Würde überhaupt etwas passieren? Sonst zeigen die Quellen nicht auf das neue Release.
        var simulation = await ProcessRunner.RunAsync("apt-get", ["-s", "-o", "Debug::NoLocking=1", "full-upgrade"], Short, ct);
        if (simulation.Success && AptOutputParser.Parse(simulation.StandardOutput).Count == 0)
        {
            Restore(rewritten, log);
            return (JobOutcome.Failed, $"Nothing to upgrade after switching to {target}: the package sources do not seem to serve it. " +
                                       "The old sources are back in place and nothing was changed.");
        }

        if (await StepAsync("upgrade (without new packages)", ["upgrade", "--without-new-pkgs"], log, ct) is { } minimal)
        {
            return minimal;
        }

        if (await StepAsync("full-upgrade", ["full-upgrade"], log, ct) is { } full)
        {
            return full;
        }

        log($"[agent] Upgrade to {target} finished.");
        return (JobOutcome.Succeeded, $"Upgraded from {codename} to {target}. A reboot is required; AIOPatcher does not reboot after a release upgrade."
                                      + await AfterwardsAsync(log, ct));
    }

    /// <summary>Ein apt-get-Schritt des Upgrades; Rückgabe: null = gut gegangen, sonst das Ergebnis des Jobs.</summary>
    private static async Task<(JobOutcome, string)?> StepAsync(string name, string[] command, Action<string> log, CancellationToken ct)
    {
        string[] args = [.. NonInteractive, .. command];
        log($"$ apt-get {string.Join(' ', args)}");
        var problems = new List<string>();
        var exit = await RunAsync("apt-get", args, Long, line =>
        {
            log(line);
            if (AptUpdateCheck.IsProblem(line))
            {
                problems.Add(line);
            }
        }, ct);
        if (exit == 0)
        {
            return null;
        }

        var why = AptUpdateCheck.ProblemSummary(problems);
        return (JobOutcome.Failed, $"apt-get {name} exited with code {exit}.{(why.Length == 0 ? " See the log for details." : why)} " +
                                   "The host is half upgraded: finish it there (apt-get full-upgrade) or go back to the snapshot.");
    }

    private sealed record Rewritten(string File, string Backup, int Entries);

    /// <summary>Eigene Quellen der Distribution auf den neuen Codenamen umschreiben, je Datei mit Sicherung.</summary>
    private static List<Rewritten> RewriteSources(string from, string to, Action<string> log)
    {
        var changes = new List<Rewritten>();
        foreach (var file in SourceFiles())
        {
            try
            {
                var text = File.ReadAllText(file);
                var (next, changed) = file.EndsWith(".sources", StringComparison.Ordinal)
                    ? ReleaseSources.RewriteDeb822(text, from, to)
                    : ReleaseSources.RewriteList(text, from, to);
                if (changed == 0)
                {
                    continue;
                }

                var backup = Backup(file);
                File.WriteAllText(file, next);
                log($"[agent] {file}: {changed} entr{(changed == 1 ? "y" : "ies")} switched from {from} to {to} (backup: {backup}).");
                changes.Add(new Rewritten(file, backup, changed));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"[agent] {file} could not be rewritten: {ex.Message}");
            }
        }

        return changes;
    }

    /// <summary>Gesicherte Dateien zurückspielen (nur solange noch nichts installiert wurde).</summary>
    private static void Restore(List<Rewritten> changes, Action<string> log)
    {
        foreach (var change in changes)
        {
            try
            {
                File.Copy(change.Backup, change.File, overwrite: true);
                log($"[agent] {change.File} restored from {change.Backup}.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"[agent] {change.File} could not be restored from {change.Backup}: {ex.Message}");
            }
        }
    }

    /// <summary>Aktive Quelleneinträge, die weiter auf das alte Release zeigen ("Datei: deb-Adresse suite").</summary>
    private static List<string> StillPointingAt(string codename)
    {
        var left = new List<string>();
        foreach (var file in SourceFiles())
        {
            try
            {
                var text = File.ReadAllText(file);
                var entries = file.EndsWith(".sources", StringComparison.Ordinal) ? AptSources.ParseSources(text) : AptSources.ParseList(text);
                left.AddRange(entries
                    .Where(e => ReleaseReadiness.PointsAtRelease(e.Suite, codename))
                    .Select(e => $"{file}: {e.Source}"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                left.Add($"{file}: not readable ({ex.Message})");
            }
        }

        return left;
    }

    /// <summary>Quelldateien unter /etc/apt, in der Reihenfolge, in der apt sie liest; der Probelauf nutzt sie auch.</summary>
    internal static List<string> SourceFiles()
    {
        var files = new List<string>();
        try
        {
            if (Directory.Exists(AptSources.SourcesDirectory))
            {
                files.AddRange(Directory.EnumerateFiles(AptSources.SourcesDirectory)
                    .Where(f => f.EndsWith(".list", StringComparison.Ordinal) || f.EndsWith(".sources", StringComparison.Ordinal))
                    .OrderBy(f => f, StringComparer.Ordinal));
            }

            if (File.Exists(AptSources.MainList))
            {
                files.Add(AptSources.MainList);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // dann eben nur, was gelesen werden konnte
        }

        return files;
    }

    private static string Backup(string file)
    {
        Directory.CreateDirectory(AptSources.BackupDirectory);
        var target = Path.Combine(AptSources.BackupDirectory, $"{Path.GetFileName(file)}.{DateTime.UtcNow:yyyyMMdd-HHmmss}");
        File.Copy(file, target, overwrite: true);
        return target;
    }

    private static (JobOutcome, string) Reject(Action<string> log, string why)
    {
        log($"[agent] Rejected: {why}");
        return (JobOutcome.Rejected, why);
    }

    private static Task<int> RunAsync(string command, string[] args, TimeSpan timeout, Action<string> onLine, CancellationToken ct) =>
        Environment.IsPrivilegedProcess
            ? ProcessRunner.RunStreamingAsync(command, args, timeout, onLine, ct)
            : ProcessRunner.RunStreamingAsync("sudo", ["-n", command, .. args], timeout, onLine, ct);
}
