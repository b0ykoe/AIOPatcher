using System.Diagnostics;
using AIOPatcher.Agent.Jobs;
using AIOPatcher.Agent.Platforms.Docker;
using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>Neue Versionen von Apps mit Update-Rezept erkennen: gegen echte, lokale Git-Repositories und ohne etwas zu verändern.</summary>
public sealed class RecipeVersionTests : IDisposable
{
    private static readonly RecipeCheck Check = new("20*");
    private readonly string _root = Path.Combine(Path.GetTempPath(), "aiop-recipe-" + Guid.NewGuid().ToString("N"));
    private readonly string _origin, _app;

    public RecipeVersionTests()
    {
        (_origin, _app) = (Path.Combine(_root, "origin"), Path.Combine(_root, "app"));
        Directory.CreateDirectory(_origin);
        Git(_origin, "init", "-q", "-b", "master");
        Commit("first");
        Git(_origin, "tag", "2026-09");
        Git(_root, "clone", "-q", _origin, _app);
    }

    public void Dispose()
    {
        // Git legt seine Objekte schreibgeschützt an, das hindert Windows am Löschen
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }

        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task NewRelease_IsFound_AndCountsAsInstalledAfterTheMerge()
    {
        Assert.Equal((null, "2026-09", null), await Look());

        Commit("small fix between two releases");
        Assert.Equal((null, "2026-09", null), await Look()); // dafür soll Mail nicht ausfallen

        Commit("next release");
        Git(_origin, "tag", "2026-11");
        Git(_origin, "tag", "-a", "2026-11b", "-m", "annotated");
        Git(_origin, "tag", "nightly-2027"); // kein Release
        Assert.Equal(("2026-11b", "2026-09", null), await Look());

        // So spielt update.sh es ein: eigene Änderungen committen, dann den Zweig holen und mergen
        File.WriteAllText(Path.Combine(_app, "local.conf"), "mine");
        Git(_app, "add", "-A");
        Git(_app, "commit", "-q", "-m", "Before update");
        Git(_app, "fetch", "-q", "origin");
        Git(_app, "merge", "-q", "origin/master", "-m", "After update");
        var (available, installed, error) = await Look(fresh: false); // gemerkte Antwort des Servers, aber neuer lokaler Stand
        Assert.Null(available);
        Assert.Null(error);
        Assert.StartsWith("2026-11", installed);
    }

    [Fact]
    public async Task Looking_ChangesNothingInTheAppFolder()
    {
        Commit("next release");
        Git(_origin, "tag", "2026-11");
        File.WriteAllText(Path.Combine(_app, "file.txt"), "edited by hand");
        string State() => string.Join('\n', Git(_app, "rev-parse", "HEAD"), Git(_app, "status", "--porcelain"), Git(_app, "for-each-ref"), File.ReadAllText(Path.Combine(_app, "file.txt")));

        var before = State();
        Assert.Equal("2026-11", (await Look()).Available);
        Assert.Equal(before, State());
    }

    [Fact]
    public async Task Problems_AreReported_NotTakenForUpToDate()
    {
        Git(_app, "remote", "set-url", "origin", Path.Combine(_root, "gone"));
        var (available, installed, error) = await Look();
        Assert.Null(available);
        Assert.Equal("2026-09", installed);
        Assert.False(string.IsNullOrEmpty(error));

        var plain = Directory.CreateDirectory(Path.Combine(_root, "plain")).FullName;
        Assert.NotNull((await RecipeVersions.CheckAsync(plain, Check, fresh: true, default)).Error);

        Git(_app, "checkout", "-q", "--detach");
        Assert.NotNull((await Look()).Error);
    }

    [Fact]
    public async Task BranchWithoutTheNewestRelease_CountsAsCurrent_OnceItsOwnStateIsInstalled()
    {
        // z. B. "legacy": Das Release liegt auf einem anderen Zweig, den das Skript nie einspielt
        List<RecipeVersions.GitRef> refs = [new("refs/heads/legacy", "a"), new("refs/tags/2026-11", "b")];
        Assert.Equal((null, null), await RecipeVersions.NewerAsync(refs, "legacy", c => Task.FromResult(c == "a")));
        Assert.Equal(("2026-11", null), await RecipeVersions.NewerAsync(refs, "legacy", _ => Task.FromResult(false)));
        Assert.Contains("master", (await RecipeVersions.NewerAsync(refs, "master", _ => Task.FromResult(false))).Error);
        Assert.NotNull((await RecipeVersions.NewerAsync(refs[..1], "legacy", _ => Task.FromResult(false))).Error);
    }

    [Fact]
    public void LsRemote_IsParsed()
    {
        var (a, b, c) = (new string('a', 40), new string('b', 40), new string('c', 40));
        var refs = RecipeVersions.Parse($"warning: redirecting\n{a}\trefs/heads/master\n{b}\trefs/tags/2026-11b^{{}}\n{c}\trefs/tags/2026-11b\n{a}\trefs/tags/2026-11\n");
        Assert.Equal(4, refs.Count);
        Assert.Equal(new RecipeVersions.GitRef("2026-11b", b), RecipeVersions.Newest(refs)); // "^{}" ist der Commit hinter dem Tag
        Assert.Null(RecipeVersions.Newest(refs.Take(1)));
    }

    [Fact]
    public async Task Inventory_AsksOnlyForAllowedApps_AndOncePerProject()
    {
        ContainerReport Container(string name, string dir, RecipeRef? recipe) =>
            new(name, "x", null, [], "running", new ComposeInfo("p", name, dir, [$"{dir}/docker-compose.yml"], true), Recipe: recipe);
        var asked = new List<string>();
        var version = new RecipeVersion(DateTime.UtcNow, "2026-09", "2026-11", null);

        var result = await DockerRecipes.WithVersionsAsync(
        [
            Container("nginx", "/opt/mailcow", new RecipeRef("mailcow", true)), Container("mysql", "/opt/mailcow", new RecipeRef("mailcow", true)),
            Container("locked", "/opt/other", new RecipeRef("mailcow", false)), Container("web", "/opt/web", null),
        ], (dir, check) =>
        {
            asked.Add($"{dir} {check.GitTags}");
            return Task.FromResult(version);
        });

        Assert.Equal(["/opt/mailcow 20*"], asked);
        Assert.Equal([version, version, null, null], result.Select(c => c.Recipe?.Version));
    }

    [Fact]
    public void PlannedRun_DoesNothingWithoutANewVersion()
    {
        var mailcow = UpdateRecipeCatalog.Find("mailcow")!;
        Assert.Null(DockerRecipes.Unneeded(mailcow, new RecipeVersion(DateTime.UtcNow, "2026-09", "2026-11", null)));

        var current = DockerRecipes.Unneeded(mailcow, new RecipeVersion(DateTime.UtcNow, "2026-11", null, null))!;
        Assert.Equal((JobOutcome.Succeeded, "mailcow: dockerized is already up to date (2026-11), nothing was changed."), (current.Outcome, current.Summary));

        var unknown = DockerRecipes.Unneeded(mailcow, new RecipeVersion(DateTime.UtcNow, "2026-09", null, "timeout"))!;
        Assert.Equal(JobOutcome.Failed, unknown.Outcome);
        Assert.Contains("nothing was changed. timeout", unknown.Summary);
    }

    [Theory]
    [InlineData(JobOutcome.Succeeded, JobOutcome.Succeeded, JobOutcome.Succeeded)]
    [InlineData(JobOutcome.Failed, JobOutcome.Succeeded, JobOutcome.Failed)]
    [InlineData(JobOutcome.Rejected, JobOutcome.Succeeded, JobOutcome.Rejected)]
    [InlineData(JobOutcome.Rejected, JobOutcome.Failed, JobOutcome.Failed)]
    public void ContainersAndScript_InOneJob_ReportTheWorseResult(JobOutcome containers, JobOutcome script, JobOutcome expected)
    {
        var result = DockerRecipes.Combine(new JobExecutionResult(containers, "2 updated."), new JobExecutionResult(script, "App done."));
        Assert.Equal((expected, "2 updated. App done."), (result.Outcome, result.Summary));
    }

    private async Task<(string? Available, string? Installed, string? Error)> Look(bool fresh = true)
    {
        var version = await RecipeVersions.CheckAsync(_app, Check, fresh, default);
        return (version.Available, version.Installed, version.Error);
    }

    private void Commit(string message)
    {
        File.WriteAllText(Path.Combine(_origin, "file.txt"), message);
        Git(_origin, "add", "-A");
        Git(_origin, "commit", "-q", "-m", message);
    }

    private static string Git(string dir, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in (string[])["-c", "user.name=test", "-c", "user.email=test@example.invalid", "-c", "core.autocrlf=false", "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", .. arguments])
        {
            start.ArgumentList.Add(argument);
        }

        using var process = Process.Start(start)!;
        var error = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {error.Result}");
        return output;
    }
}
