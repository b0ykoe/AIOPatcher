using System.Collections.Concurrent;
using AIOPatcher.Agent.Inventory;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Docker;

/// <summary>
/// Gibt es eine neue Version einer App mit Update-Rezept? Nur lesende Git-Befehle im Projektordner, bewusst nicht die
/// Prüfoption des App-Skripts: "update.sh --check" von mailcow holt vorher neue Dateien, überschreibt sich selbst und führt
/// den pre_update_hook aus. Neu ist eine Version, wenn weder der Stand des Zweigs noch das neueste Release-Tag des Servers im
/// lokalen Stand steckt; einzelne Commits zwischen zwei Releases zählen nicht.
/// </summary>
public static class RecipeVersions
{
    private const string Heads = "refs/heads/";
    private const string Tags = "refs/tags/";
    private const string Peeled = "^{}";

    private static readonly TimeSpan LocalTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RemoteTimeout = TimeSpan.FromSeconds(30);

    /// <summary>So lange gilt die Antwort des Git-Servers; verglichen wird mit dem lokalen Stand jedes Mal neu.</summary>
    public static readonly TimeSpan CacheFor = TimeSpan.FromHours(6);

    /// <summary>Nach einem Fehler (Server nicht erreichbar) früher wieder versuchen.</summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(25);

    private static readonly ConcurrentDictionary<string, Answer> Cache = new();

    /// <summary>Zeile von "git ls-remote": voller Name und Commit.</summary>
    public sealed record GitRef(string Name, string Commit);

    private sealed record Answer(DateTime At, IReadOnlyList<GitRef> Refs, string? Error);

    /// <param name="fresh">Den Git-Server auf jeden Fall fragen (direkt vor einem Lauf).</param>
    public static async Task<RecipeVersion> CheckAsync(string workingDir, RecipeCheck check, bool fresh, CancellationToken ct)
    {
        try
        {
            var head = await GitAsync(workingDir, ["symbolic-ref", "--short", "HEAD"], LocalTimeout, ct);
            var branch = head.StandardOutput.Trim();
            if (!head.Success || branch.Length == 0)
            {
                return Failed(DateTime.UtcNow, FirstLine(head.StandardError) ?? "The app folder is not on a Git branch.");
            }

            var answer = await RemoteAsync(workingDir, branch, check, fresh, ct);
            var described = await GitAsync(workingDir, ["describe", "--tags", "--abbrev=0", "--match", check.GitTags, "HEAD"], LocalTimeout, ct);
            var installed = described.Success ? NullIfEmpty(described.StandardOutput.Trim()) : null;
            if (answer.Error is not null)
            {
                return Failed(answer.At, answer.Error) with { Installed = installed };
            }

            var (available, error) = await NewerAsync(answer.Refs, branch, commit => ContainsAsync(workingDir, commit, ct));
            return new RecipeVersion(answer.At, installed, available, error);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return Failed(DateTime.UtcNow, "git is not installed.");
        }
        catch (TimeoutException e)
        {
            return Failed(DateTime.UtcNow, e.Message);
        }
    }

    /// <summary>Neuestes Release, das noch nicht eingespielt ist; null = aktuell.</summary>
    /// <param name="contains">Steckt dieser Commit im lokalen Stand?</param>
    public static async Task<(string? Available, string? Error)> NewerAsync(IReadOnlyList<GitRef> refs, string branch, Func<string, Task<bool>> contains)
    {
        if (refs.FirstOrDefault(r => r.Name == Heads + branch) is not { } head)
        {
            return (null, $"Branch {branch} does not exist on the Git server.");
        }

        // Mehr als den Stand des Zweigs spielt das Skript nicht ein (wichtig für Zweige ohne die neuesten Release-Tags)
        if (await contains(head.Commit))
        {
            return (null, null);
        }

        if (Newest(refs) is not { } newest)
        {
            return (null, "No release found on the Git server.");
        }

        return (await contains(newest.Commit) ? null : newest.Name, null);
    }

    /// <summary>
    /// Neuestes Release-Tag mit seinem Commit. Die Namen sortieren sich nach Datum ("2026-11" vor "2026-11b"). Bei annotierten
    /// Tags nennt die Zeile mit "^{}" den Commit.
    /// </summary>
    public static GitRef? Newest(IEnumerable<GitRef> refs)
    {
        var tags = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in refs.Where(r => r.Name.StartsWith(Tags, StringComparison.Ordinal)).OrderBy(r => r.Name.EndsWith(Peeled, StringComparison.Ordinal)))
        {
            var name = r.Name[Tags.Length..];
            tags[name.EndsWith(Peeled, StringComparison.Ordinal) ? name[..^Peeled.Length] : name] = r.Commit;
        }

        return tags.Count == 0 ? null : new GitRef(tags.Last().Key, tags.Last().Value);
    }

    /// <summary>Ausgabe von "git ls-remote": je Zeile Commit, Tabulator, Name.</summary>
    public static List<GitRef> Parse(string output) => output
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(line => line.Split('\t', 2))
        .Where(p => p.Length == 2 && p[0].Length >= 40 && p[0].All(char.IsAsciiHexDigit) && p[1].StartsWith("refs/", StringComparison.Ordinal))
        .Select(p => new GitRef(p[1], p[0]))
        .ToList();

    private static async Task<Answer> RemoteAsync(string workingDir, string branch, RecipeCheck check, bool fresh, CancellationToken ct)
    {
        var key = $"{workingDir}|{branch}|{check.GitTags}";
        var now = DateTime.UtcNow;
        if (!fresh && Cache.TryGetValue(key, out var cached) && now - cached.At < (cached.Error is null ? CacheFor : RetryAfter))
        {
            return cached;
        }

        Answer answer;
        try
        {
            var result = await GitAsync(workingDir, ["ls-remote", "origin", Heads + branch, Tags + check.GitTags], RemoteTimeout, ct);
            answer = result.Success
                ? new Answer(now, Parse(result.StandardOutput), null)
                : new Answer(now, [], FirstLine(result.StandardError) ?? $"git ls-remote failed (exit code {result.ExitCode}).");
        }
        catch (TimeoutException)
        {
            answer = new Answer(now, [], "The Git server did not answer in time.");
        }

        return Cache[key] = answer;
    }

    /// <summary>Unbekannte Commits (noch nie geholt) beantwortet Git mit einem Fehler: auch dann steckt er nicht im lokalen Stand.</summary>
    private static async Task<bool> ContainsAsync(string workingDir, string commit, CancellationToken ct) =>
        (await GitAsync(workingDir, ["merge-base", "--is-ancestor", commit, "HEAD"], LocalTimeout, ct)).Success;

    private static Task<ProcessResult> GitAsync(string workingDir, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
        ProcessRunner.RunAsync("git", ["-C", workingDir, .. arguments], timeout, ct);

    private static RecipeVersion Failed(DateTime at, string error) => new(at, null, null, error.Length > 300 ? error[..300] : error);

    private static string? FirstLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;
}
