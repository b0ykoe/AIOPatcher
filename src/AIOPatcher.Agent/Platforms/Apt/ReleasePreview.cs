using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using AIOPatcher.Agent.Inventory;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Apt;

/// <summary>
/// Probelauf des Release-Upgrades (release.preview, Debian): Er rechnet durch, was das Upgrade täte, und lässt den
/// Host dabei in Ruhe. Dafür schreibt er die Paketquellen in ein eigenes Verzeichnis um – genau nach derselben Regel
/// wie der echte Upgrade, also nur die Quellen der Distribution – und lässt apt dort mit eigenen Listen und eigenem
/// Zwischenspeicher rechnen. Am System ändert sich nichts: keine Quelle, kein Paket, kein Dienst. Das Verzeichnis
/// ist danach wieder weg.
///
/// Dazu sagt er für jede Quelle, die auf dem alten Release steht, ob die Adresse das neue Release überhaupt schon
/// anbietet. Das ist die Antwort auf den häufigsten Blocker: eine Fremdquelle, die noch auf das alte Release zeigt.
/// </summary>
[UnsupportedOSPlatform("windows")]
public static class ReleasePreview
{
    /// <summary>
    /// Arbeitsverzeichnis. /var/tmp, nicht /tmp: die Paketlisten des neuen Releases sind einige zehn Megabyte, und
    /// /tmp liegt oft im Arbeitsspeicher.
    /// </summary>
    public const string WorkDirectory = "/var/tmp/aiopatcher-release-preview";

    /// <summary>So viele Quellen fragt der Probelauf höchstens beim Anbieter nach; der Rest bleibt ungeprüft.</summary>
    private const int MaxProbes = 30;

    private static readonly TimeSpan UpdateTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan SimulationTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    public static async Task<ReleasePreviewReport> RunAsync(bool includePrerelease, Action<string> log, CancellationToken ct)
    {
        var os = ReleaseReadinessCheck.ReadOsRelease();
        var distro = os.GetValueOrDefault("ID")?.Trim().ToLowerInvariant();
        var codename = os.GetValueOrDefault("VERSION_CODENAME")?.Trim();

        ReleasePreviewReport Nothing(string method, string problem)
        {
            log($"[agent] No dry run: {problem}");
            return new ReleasePreviewReport(codename, null, method, false, problem, 0, 0, 0, -1, 0, 0, [], [], [], DateTime.UtcNow);
        }

        if (!ReleaseReadinessCheck.Available)
        {
            return Nothing(ReleaseReadinessReport.Methods.None, "This host has no apt: AIOPatcher does not know a release upgrade path for it.");
        }

        if (File.Exists("/usr/bin/pveversion"))
        {
            return Nothing(ReleaseReadinessReport.Methods.Proxmox,
                "Proxmox upgrades along its own path with the distribution's check script (pve8to9, pbs3to4); AIOPatcher does not try that out.");
        }

        if (distro == "ubuntu")
        {
            return Nothing(ReleaseReadinessReport.Methods.DoReleaseUpgrade,
                "Ubuntu upgrades through do-release-upgrade. That tool rewrites the package sources itself and disables third-party ones, " +
                "so there is nothing for AIOPatcher to compute beforehand.");
        }

        if (distro != "debian")
        {
            return Nothing(ReleaseReadinessReport.Methods.None,
                $"{(distro ?? "unknown")} {(os.GetValueOrDefault("VERSION_ID") ?? "").Trim()}".Trim() + ": no upgrade path known. Only Debian has a dry run.");
        }

        if (string.IsNullOrEmpty(codename))
        {
            return Nothing(ReleaseReadinessReport.Methods.Apt, "The host does not report a codename (VERSION_CODENAME): the package sources cannot be rewritten.");
        }

        if (DistroReleases.NextDebian(codename, includePrerelease) is not { } target)
        {
            return Nothing(ReleaseReadinessReport.Methods.Apt, $"{codename} is the newest release AIOPatcher knows: there is nothing to try out.");
        }

        log($"[agent] Dry run: what would the upgrade from {codename} to {target} do? " +
            $"Computed in {WorkDirectory}; nothing on this host is touched.");

        var sources = new List<ReleasePreviewSource>();
        var problems = new List<string>();
        try
        {
            Prepare();
            var files = WriteSources(codename, target, log);
            if (files == 0)
            {
                return Nothing(ReleaseReadinessReport.Methods.Apt, "No readable package sources under /etc/apt: nothing to compute.");
            }

            sources.AddRange(await DescribeSourcesAsync(codename, target, ct));

            var lines = new List<string>();
            log("$ apt-get update (with the sources of " + target + ", in its own directory)");
            var exit = await RunAsync("apt-get",
                [.. AptOptions, "-o", "APT::Get::List-Cleanup=0", "-o", "Acquire::Languages=none", "update"],
                UpdateTimeout, line =>
                {
                    log(line);
                    lines.Add(line);
                }, ct);
            problems.AddRange(lines.Where(AptUpdateCheck.IsProblem).Distinct(StringComparer.Ordinal).Take(10));
            if (!AptUpdateCheck.Analyze(exit, lines).CanContinue)
            {
                return new ReleasePreviewReport(codename, target, ReleaseReadinessReport.Methods.Apt, false,
                    $"apt-get update with the sources of {target} failed (exit {exit}): the packages of the new release could not be read.",
                    0, 0, 0, -1, 0, 0, [], sources, problems, DateTime.UtcNow);
            }

            log("$ apt-get -s full-upgrade");
            var simulation = await RunCapturedAsync("apt-get", [.. AptOptions, "-s", "-o", "Debug::NoLocking=1", "full-upgrade"], SimulationTimeout, ct);
            var changes = ReleasePreviewOutput.Parse(simulation.StandardOutput + "\n" + simulation.StandardError);
            problems.AddRange(changes.Warnings.Where(w => !problems.Contains(w, StringComparer.Ordinal)));

            if (changes.Upgraded + changes.Installed + changes.Removed == 0)
            {
                problems.Add($"Nothing would be upgraded: the package sources do not seem to serve {target} yet.");
            }

            log($"[agent] Dry run done: {changes.Upgraded} upgraded, {changes.Installed} new, {changes.Removed} removed, " +
                $"{(changes.KeptBack < 0 ? 0 : changes.KeptBack)} kept back.");

            return new ReleasePreviewReport(codename, target, ReleaseReadinessReport.Methods.Apt, true, null,
                changes.Upgraded, changes.Installed, changes.Removed, changes.KeptBack,
                changes.DownloadBytes, changes.DiskBytes,
                changes.RemovedPackages.Take(50).ToList(), sources, problems.Take(10).ToList(), DateTime.UtcNow);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException)
        {
            return new ReleasePreviewReport(codename, target, ReleaseReadinessReport.Methods.Apt, false,
                $"The dry run could not be completed: {ex.Message}", 0, 0, 0, -1, 0, 0, [], sources, problems, DateTime.UtcNow);
        }
        finally
        {
            CleanUp(log);
        }
    }

    /// <summary>Optionen, mit denen apt ausschließlich im Arbeitsverzeichnis liest und schreibt.</summary>
    private static string[] AptOptions =>
    [
        "-o", $"Dir::Etc::sourcelist={WorkDirectory}/etc/sources.list",
        "-o", $"Dir::Etc::sourceparts={WorkDirectory}/etc/sources.list.d",
        "-o", $"Dir::State::Lists={WorkDirectory}/lists",
        "-o", $"Dir::Cache={WorkDirectory}/cache",
    ];

    private static void Prepare()
    {
        CleanUp(null);
        Directory.CreateDirectory($"{WorkDirectory}/etc/sources.list.d");
        Directory.CreateDirectory($"{WorkDirectory}/lists/partial");
        Directory.CreateDirectory($"{WorkDirectory}/cache/archives/partial");
    }

    private static void CleanUp(Action<string>? log)
    {
        try
        {
            if (Directory.Exists(WorkDirectory))
            {
                Directory.Delete(WorkDirectory, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log?.Invoke($"[agent] {WorkDirectory} could not be removed: {ex.Message}. It holds only package lists and can be deleted by hand.");
        }
    }

    /// <summary>
    /// Alle Quelldateien umgeschrieben in das Arbeitsverzeichnis legen – nach derselben Regel wie der echte Upgrade,
    /// also nur die Quellen der Distribution. Rückgabe: Zahl der geschriebenen Dateien.
    /// </summary>
    private static int WriteSources(string codename, string target, Action<string> log)
    {
        var written = 0;
        var rewritten = 0;
        foreach (var file in DistroUpgrade.SourceFiles())
        {
            try
            {
                var text = File.ReadAllText(file);
                var (next, changed) = file.EndsWith(".sources", StringComparison.Ordinal)
                    ? ReleaseSources.RewriteDeb822(text, codename, target)
                    : ReleaseSources.RewriteList(text, codename, target);
                var name = string.Equals(file, AptSources.MainList, StringComparison.Ordinal)
                    ? $"{WorkDirectory}/etc/sources.list"
                    : $"{WorkDirectory}/etc/sources.list.d/{Path.GetFileName(file)}";
                File.WriteAllText(name, next);
                written++;
                rewritten += changed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                log($"[agent] {file} could not be read for the dry run: {ex.Message}");
            }
        }

        log($"[agent] {written} source file(s) copied, {rewritten} entr{(rewritten == 1 ? "y" : "ies")} switched to {target} (copies only).");
        return written;
    }

    /// <summary>
    /// Jede Quelle, die auf dem alten Release steht: Welche Suite bräuchte sie, stellt der Upgrade sie selbst um, und
    /// bietet die Adresse das neue Release schon an? Fremdquellen zuerst – die sind die Arbeit, die jemand hat.
    /// </summary>
    private static async Task<List<ReleasePreviewSource>> DescribeSourcesAsync(string codename, string target, CancellationToken ct)
    {
        var groups = ReleaseReadinessCheck.ReadSourceEntries()
            .Where(e => ReleaseReadiness.PointsAtRelease(e.Entry.Suite, codename))
            .GroupBy(e => e.Entry.Source, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(e => AptSources.IsProtected(e.Entry.Uri))
            .ThenBy(e => e.Entry.Source, StringComparer.Ordinal)
            .ToList();

        using var client = new HttpClient { Timeout = ProbeTimeout };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("aiopatcher-agent");

        var result = new List<ReleasePreviewSource>();
        foreach (var (file, entry) in groups)
        {
            var suite = target + entry.Suite[codename.Length..];
            var available = result.Count < MaxProbes ? await OffersAsync(client, entry.Uri, suite, ct) : null;
            result.Add(new ReleasePreviewSource(entry.Source, file, suite, available, AptSources.IsProtected(entry.Uri)));
        }

        return result;
    }

    /// <summary>
    /// Antwortet diese Adresse für die neue Suite mit einer Release-Datei? Genau die fragt auch apt zuerst ab.
    /// null = nicht prüfbar (keine HTTP-Adresse, Zeitüberschreitung, Netz weg).
    /// </summary>
    private static async Task<bool?> OffersAsync(HttpClient client, string uri, string suite, CancellationToken ct)
    {
        if (!Uri.TryCreate($"{uri.TrimEnd('/')}/dists/{Uri.EscapeDataString(suite)}/Release", UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https"))
        {
            return null; // file:, cdrom:, mirror+http: und andere: der Probelauf misst sie nicht
        }

        try
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            using var response = await client.SendAsync(head, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode != HttpStatusCode.MethodNotAllowed)
            {
                return response.IsSuccessStatusCode;
            }

            // Manche Spiegel beantworten nur GET
            using var get = new HttpRequestMessage(HttpMethod.Get, url);
            using var fallback = await client.SendAsync(get, HttpCompletionOption.ResponseHeadersRead, ct);
            return fallback.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static Task<int> RunAsync(string command, string[] args, TimeSpan timeout, Action<string> onLine, CancellationToken ct) =>
        Environment.IsPrivilegedProcess
            ? ProcessRunner.RunStreamingAsync(command, args, timeout, onLine, ct)
            : ProcessRunner.RunStreamingAsync("sudo", ["-n", command, .. args], timeout, onLine, ct);

    private static Task<ProcessResult> RunCapturedAsync(string command, string[] args, TimeSpan timeout, CancellationToken ct) =>
        Environment.IsPrivilegedProcess
            ? ProcessRunner.RunAsync(command, args, timeout, ct)
            : ProcessRunner.RunAsync("sudo", ["-n", command, .. args], timeout, ct);

    /// <summary>Kurzfassung für die Zusammenfassung des Auftrags.</summary>
    public static string Summarize(ReleasePreviewReport report)
    {
        if (!report.Ran)
        {
            return report.Problem ?? "No dry run.";
        }

        var blocking = report.Blocking.Count();
        return $"{report.TargetName}: {report.Upgraded} upgraded, {report.Installed} new, {report.Removed} removed" +
               (report.KeptBack > 0 ? $", {report.KeptBack} kept back" : "") +
               (blocking > 0 ? $"; {blocking} third-party source(s) still on {report.Codename}." : ".");
    }
}
