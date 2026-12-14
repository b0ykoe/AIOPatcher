using System.Text.RegularExpressions;
using AIOPatcher.Agent.Inventory;
using AIOPatcher.Agent.Jobs;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Docker;

/// <summary>
/// Container aktualisieren. Compose: neues Image ziehen und nur diese Dienste neu erstellen
/// ("docker compose pull &lt;dienste&gt;", "up -d --no-deps &lt;dienste&gt;"), je Compose-Projekt gebündelt, danach prüfen, ob
/// sie wieder laufen. Gestoppte Container bekommen das neue Image, bleiben aber gestoppt ("up --no-start"). Selbst gebaute
/// Dienste (build: ohne Image aus einer Registry) werden stattdessen neu gebaut ("build --pull": aktuelles Basis-Image). Volumes,
/// Netzwerke und Einstellungen bleiben, die Compose-Datei wird nicht verändert. Der Server nennt nur Containernamen;
/// Projekt, Dateien und Ordner liest der Agent selbst aus den Labels der Container.
/// Container ohne Compose (docker run) legt <see cref="DockerStandalone"/> neu an. Nicht unterstützt (mit klarer Meldung):
/// Portainer-Stacks, deren Compose-Datei nur in Portainers Datenbereich liegt, und übrig gebliebene Container, deren Dienst
/// nicht mehr in der Compose-Datei steht.
/// </summary>
public static partial class DockerUpdater
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan PullTimeout = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan UpTimeout = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(60);

    /// <summary>Höchstens so viele Container je Auftrag ("Alle aktualisieren").</summary>
    public const int MaxContainers = 100;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_.-]{0,127}$")]
    private static partial Regex ContainerName();

    public static bool IsValidName(string name) => ContainerName().IsMatch(name);

    /// <summary>Compose v2 ("docker compose") oder v1 ("docker-compose"); null = keins installiert.</summary>
    public static async Task<string[]?> FindComposeAsync(CancellationToken ct)
    {
        try
        {
            if ((await ProcessRunner.RunAsync("docker", ["compose", "version"], ShortTimeout, ct)).Success)
            {
                return ["docker", "compose"];
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return new[] { "/usr/local/bin/docker-compose", "/usr/bin/docker-compose" }.FirstOrDefault(File.Exists) is { } v1 ? [v1] : null;
    }

    /// <summary>Gemeinsame Argumente: Projekt, Projektordner, Compose-Dateien (wie beim ursprünglichen Start).</summary>
    public static List<string> ProjectArguments(ComposeInfo compose)
    {
        var args = new List<string> { "-p", compose.Project };
        if (compose.WorkingDir is { } dir)
        {
            args.AddRange(["--project-directory", dir]);
        }

        foreach (var file in compose.ConfigFiles)
        {
            args.AddRange(["-f", file]);
        }

        return args;
    }

    /// <summary>Warum sich dieser Container nicht per Compose aktualisieren lässt; null = es geht.</summary>
    public static string? NotUpdatable(ComposeInfo compose) => compose switch
    {
        { FilesFound: false } when compose.ConfigFiles.Any(f => f.StartsWith("/data/compose/", StringComparison.Ordinal)) =>
            "Container belongs to a Portainer stack (compose file lives inside Portainer). Use \"Pull and redeploy\" in Portainer.",
        { FilesFound: false } => $"Compose file not found on the host: {string.Join(", ", compose.ConfigFiles.DefaultIfEmpty("(none recorded)"))}.",
        _ => null,
    };

    /// <summary>Ein Container eines Projekts: Dienst und ob er vorher lief (gestoppte werden neu angelegt, aber nicht gestartet).</summary>
    public sealed record UpdateTarget(string Name, string Service, bool Running, string? ImageId = null, string Image = "");

    public sealed record ProjectPlan(ComposeInfo Compose, IReadOnlyList<UpdateTarget> Targets);

    /// <summary>Gilt als laufend (nach dem Update wieder gestartet): running, restarting, paused.</summary>
    public static bool WasRunning(string? state) => state is "running" or "restarting" or "paused";

    /// <summary>Gleiches Projekt, gleicher Ordner, gleiche Dateien = ein Compose-Aufruf.</summary>
    public static string ProjectKey(ComposeInfo compose) => $"{compose.Project}|{compose.WorkingDir}|{string.Join(',', compose.ConfigFiles)}";

    /// <summary>
    /// Container nach Compose-Projekt bündeln (gleiches Projekt, gleicher Ordner, gleiche Dateien = ein Aufruf). Container ohne
    /// Compose kommen in Standalone, was sich nicht per Compose aktualisieren lässt, mit Grund in Skipped.
    /// </summary>
    public static (List<ProjectPlan> Projects, List<string> Standalone, List<(string Name, string Reason)> Skipped) Plan(
        IEnumerable<(string Name, ComposeInfo? Compose, string? State, string? ImageId, string Image)> containers)
    {
        var skipped = new List<(string Name, string Reason)>();
        var standalone = new List<string>();
        var keys = new List<string>();
        var projects = new List<(ComposeInfo Compose, List<UpdateTarget> Targets)>();
        foreach (var (name, compose, state, imageId, image) in containers)
        {
            if (compose is null)
            {
                if (!standalone.Contains(name))
                {
                    standalone.Add(name);
                }

                continue;
            }

            if (NotUpdatable(compose) is { } reason)
            {
                skipped.Add((name, reason));
                continue;
            }

            var key = ProjectKey(compose);
            var index = keys.IndexOf(key);
            if (index < 0)
            {
                keys.Add(key);
                projects.Add((compose, []));
                index = projects.Count - 1;
            }

            if (projects[index].Targets.All(t => t.Name != name))
            {
                projects[index].Targets.Add(new UpdateTarget(name, compose.Service, WasRunning(state), imageId, image));
            }
        }

        return (projects.Select(p => new ProjectPlan(p.Compose, p.Targets)).ToList(), standalone, skipped);
    }

    /// <summary>Dienste in Reihenfolge, ohne Doppelte (skalierte Dienste haben mehrere Container).</summary>
    public static List<string> Services(IEnumerable<UpdateTarget> targets) => targets.Select(t => t.Service).Distinct().ToList();

    [GeneratedRegex(@"no such service:\s*""?(?<name>[A-Za-z0-9._-]+)", RegexOptions.IgnoreCase)]
    private static partial Regex NoSuchService();

    /// <summary>
    /// Compose-Befehl für mehrere Dienste. Kennt Compose einen davon nicht ("no such service"), bricht es für alle ab und nennt
    /// nur den ersten: diesen weglassen und mit den übrigen wiederholen. Die Inventur erkennt solche Container schon vorher; hier
    /// geht es um alles, was sich seitdem geändert hat oder sich nicht prüfen ließ (z. B. docker-compose v1).
    /// </summary>
    /// <param name="run">Führt den Befehl für diese Dienste aus, reicht jede Ausgabezeile weiter und liefert den Exitcode.</param>
    public static async Task<(bool Success, List<string> Missing)> RunForKnownServicesAsync(
        IReadOnlyList<string> services, Func<IReadOnlyList<string>, Action<string>, Task<int>> run)
    {
        var remaining = services.ToList();
        var missing = new List<string>();
        while (remaining.Count > 0)
        {
            string? unknown = null;
            var exitCode = await run(remaining, line =>
            {
                if (NoSuchService().Match(line) is { Success: true } m && remaining.Contains(m.Groups["name"].Value))
                {
                    unknown ??= m.Groups["name"].Value;
                }
            });
            if (exitCode == 0)
            {
                return (true, missing);
            }

            if (unknown is null)
            {
                return (false, missing);
            }

            remaining.Remove(unknown);
            missing.Add(unknown);
        }

        return (true, missing);
    }

    /// <summary>
    /// Container eines Ziels, das unter seinem alten Namen nicht mehr da ist: Compose v2 legt Container aus v1-Zeiten
    /// ("projekt_dienst_1") als "projekt-dienst-1" neu an, und ein inzwischen gesetztes container_name ändert den Namen ebenso.
    /// </summary>
    public static ContainerReport? FindRenamed(ProjectPlan project, UpdateTarget target, IReadOnlyList<ContainerReport> containers)
    {
        var sameService = containers.Where(c => c.Compose?.Service == target.Service).ToList();
        var v1Prefix = $"{project.Compose.Project}_{target.Service}_";
        if (target.Name.StartsWith(v1Prefix, StringComparison.Ordinal)
            && sameService.FirstOrDefault(c => c.Name == $"{project.Compose.Project}-{target.Service}-{target.Name[v1Prefix.Length..]}") is { } v2)
        {
            return v2;
        }

        // Skalierter Dienst: ohne passenden Namen nicht raten, welcher Container gemeint ist
        return sameService is [var only] && project.Targets.Count(t => t.Service == target.Service) == 1 ? only : null;
    }

    public static Task<JobExecutionResult> UpdateAsync(string name, Action<string> log, CancellationToken ct) => UpdateManyAsync([name], log, ct);

    /// <summary>
    /// Container aktualisieren, je Compose-Projekt gebündelt: ein "pull" (bzw. "build --pull") für alle Dienste des Projekts,
    /// dann "up -d --no-deps" für die vorher laufenden und "up --no-start --no-deps" für gestoppte. Container ohne Compose
    /// danach einzeln. Was fehlschlägt, hält die übrigen nicht auf.
    /// </summary>
    public static async Task<JobExecutionResult> UpdateManyAsync(IReadOnlyList<string> names, Action<string> log, CancellationToken ct)
    {
        var single = names.Count == 1;
        var valid = names.Where(IsValidName).Distinct().Take(MaxContainers).ToList();
        if (valid.Count == 0)
        {
            return new JobExecutionResult(JobOutcome.Rejected, names.Count == 0 ? "No container given." : "Invalid container name.");
        }

        var failed = new List<(string Name, string Reason)>();
        var found = new List<(string Name, ContainerState State)>();
        foreach (var name in valid)
        {
            if (await InspectAsync(name, ct) is { } state)
            {
                found.Add((name, state));
            }
            else
            {
                failed.Add((name, $"Container {name} not found."));
            }
        }

        var (projects, standalone, skipped) = Plan(found.Select(f => (f.Name, f.State.Compose, (string?)f.State.Status, f.State.ImageId, f.State.Image)));
        foreach (var (name, reason) in skipped)
        {
            log($"[agent] {name}: skipped. {reason}");
        }

        var results = new List<TargetResult>();
        if (projects.Count > 0)
        {
            var command = await FindComposeAsync(ct);
            foreach (var project in projects)
            {
                if (command is null)
                {
                    const string missing = "Neither \"docker compose\" nor \"docker-compose\" is installed.";
                    skipped.AddRange(project.Targets.Select(t => (t.Name, missing)));
                    log($"[agent] {project.Compose.Project}: skipped. {missing}");
                    continue;
                }

                // Projekte mit App-eigenem Update-Skript (z. B. mailcow) nicht einzeln ziehen: Versionen gehören dort zusammen
                if (await DockerRecipes.ForProjectAsync(project.Compose, ct) is { } recipe)
                {
                    foreach (var target in project.Targets)
                    {
                        var viaRecipe = $"{target.Name} belongs to {recipe.App}; update it with {recipe.Name} (update recipe \"{recipe.Id}\"), not by pulling single containers.";
                        log($"[agent] {viaRecipe}");
                        skipped.Add((target.Name, viaRecipe));
                    }

                    continue;
                }

                results.AddRange(await UpdateProjectAsync(command, project, log, ct));
            }
        }

        results.AddRange(await UpdateStandaloneAsync(standalone, log, ct));
        skipped.AddRange(results.Where(r => r.SkipReason is not null).Select(r => (r.Name, r.SkipReason!)));
        failed.AddRange(results.Where(r => r.Error is not null).Select(r => (r.Name, r.Error!)));
        var ok = results.Where(r => r is { Error: null, SkipReason: null }).ToList();

        if (single)
        {
            return ok is [var one] ? new JobExecutionResult(JobOutcome.Succeeded, one.Summary)
                : failed is [var f, ..] ? new JobExecutionResult(JobOutcome.Failed, f.Reason)
                : new JobExecutionResult(JobOutcome.Rejected, skipped is [var s, ..] ? s.Reason : "Nothing to update.");
        }

        var summary = Summarize(ok.Count(r => r.Changed), ok.Count(r => !r.Changed), skipped.Select(s => s.Name).ToList(), failed.Select(f => f.Name).ToList());
        log($"[agent] {summary}");
        var outcome = failed.Count > 0 ? JobOutcome.Failed : ok.Count == 0 ? JobOutcome.Rejected : JobOutcome.Succeeded;
        return new JobExecutionResult(outcome, summary);
    }

    /// <summary>"Containers: 3 updated, 1 already current, 1 skipped (a), 1 failed (b)."</summary>
    public static string Summarize(int updated, int current, IReadOnlyList<string> skipped, IReadOnlyList<string> failed)
    {
        var parts = new List<string>();
        if (updated > 0)
        {
            parts.Add($"{updated} updated");
        }

        if (current > 0)
        {
            parts.Add($"{current} already current");
        }

        if (skipped.Count > 0)
        {
            parts.Add($"{skipped.Count} skipped ({Names(skipped)})");
        }

        if (failed.Count > 0)
        {
            parts.Add($"{failed.Count} failed ({Names(failed)})");
        }

        return $"Containers: {(parts.Count == 0 ? "nothing to do" : string.Join(", ", parts))}.";

        static string Names(IReadOnlyList<string> names) => string.Join(", ", names.Take(5)) + (names.Count > 5 ? $" +{names.Count - 5}" : "");
    }

    /// <param name="Error">null = erfolgreich (läuft wieder bzw. neu angelegt und gestoppt).</param>
    /// <param name="SkipReason">Bewusst nicht aktualisiert (Dienst nicht mehr in der Compose-Datei, nicht sicher neu anzulegen); sonst null.</param>
    public sealed record TargetResult(string Name, bool Changed, string Summary, string? Error = null, string? SkipReason = null);

    /// <summary>Container ohne Compose nacheinander über die Docker-API neu anlegen (<see cref="DockerStandalone"/>).</summary>
    private static async Task<List<TargetResult>> UpdateStandaloneAsync(IReadOnlyList<string> names, Action<string> log, CancellationToken ct)
    {
        if (names.Count == 0)
        {
            return [];
        }

        DockerEngine? engine;
        try
        {
            engine = await DockerEngine.ConnectAsync(ct);
        }
        catch (DockerEngineException e)
        {
            log($"[agent] {e.Message}");
            return names.Select(n => new TargetResult(n, false, "", $"{n}: {e.Message}")).ToList();
        }

        if (engine is null)
        {
            var reason = DockerStandalone.Reason(RecreateState.NoEngine);
            log($"[agent] {string.Join(", ", names)}: skipped. {reason}");
            return names.Select(n => new TargetResult(n, false, "", SkipReason: $"{n}: {reason}")).ToList();
        }

        using (engine)
        {
            var tools = new DockerStandalone.Tools(PullAsync, id => ShowLogsAsync(id, log), Task.Delay, Environment.MachineName);
            var results = new List<TargetResult>();
            foreach (var name in names)
            {
                results.Add(await DockerStandalone.UpdateAsync(engine, name, tools, log, ct));
            }

            return results;
        }

        async Task<bool> PullAsync(string image, string? platform, CancellationToken token)
        {
            string[] args = ["pull", .. platform is null ? Array.Empty<string>() : ["--platform", platform], image];
            log($"$ docker {string.Join(' ', args)}");
            try
            {
                return await ProcessRunner.RunStreamingAsync("docker", args, PullTimeout, log, token) == 0;
            }
            catch (TimeoutException e)
            {
                log($"[agent] {e.Message}");
                return false;
            }
        }
    }

    private static async Task ShowLogsAsync(string container, Action<string> log)
    {
        var logs = await ProcessRunner.RunAsync("docker", ["logs", "--tail", "20", container], ShortTimeout, CancellationToken.None);
        foreach (var line in (logs.StandardOutput + logs.StandardError).Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(20))
        {
            log($"  | {line}");
        }
    }

    private static async Task<List<TargetResult>> UpdateProjectAsync(string[] command, ProjectPlan project, Action<string> log, CancellationToken ct)
    {
        var compose = project.Compose;
        var targets = project.Targets;
        var baseArgs = command.Skip(1).Concat(ProjectArguments(compose)).ToList();
        var shown = $"{string.Join(' ', command)} {string.Join(' ', ProjectArguments(compose))}";
        var workDir = compose.WorkingDir is { } d && Directory.Exists(d) ? d : null;
        var results = new List<TargetResult>();
        string Label() => targets.Count == 1 ? targets[0].Name : $"project {compose.Project}";
        foreach (var target in targets)
        {
            log($"[agent] {target.Name}: project {compose.Project}, service {target.Service}, image {target.Image}{(target.Running ? "" : " (stopped, stays stopped)")}");
        }

        List<TargetResult> AllFailed(string reason) => [.. results, .. targets.Select(t => new TargetResult(t.Name, false, "", reason))];

        // Selbst gebaut (build:, Image in keiner Registry): neu bauen mit aktuellem Basis-Image statt ziehen
        var builds = await DockerBuild.ProjectAsync(compose, ct);
        var built = new HashSet<string>();
        foreach (var target in targets.Where(t => builds.ContainsKey(t.Service)))
        {
            if (await IsLocalImageAsync(target.ImageId, ct))
            {
                built.Add(target.Name);
            }
        }

        var buildServices = Services(targets.Where(t => built.Contains(t.Name)));
        var pullServices = Services(targets.Where(t => !built.Contains(t.Name))).Except(buildServices).ToList();
        if (buildServices.Count > 0)
        {
            log($"$ {shown} build --pull {string.Join(' ', buildServices)}");
            if (await ProcessRunner.RunStreamingAsync(command[0], [.. baseArgs, "build", "--pull", .. buildServices], PullTimeout, log, ct, workDir) != 0)
            {
                return AllFailed($"Building the image for {Label()} failed (see log). The container was not changed.");
            }
        }

        if (pullServices.Count > 0)
        {
            var (pulled, missing) = await RunForKnownServicesAsync(pullServices, (services, onLine) =>
            {
                log($"$ {shown} pull {string.Join(' ', services)}");
                return ProcessRunner.RunStreamingAsync(command[0], [.. baseArgs, "pull", .. services], PullTimeout, line => { log(line); onLine(line); }, ct, workDir);
            });

            // Übrig gebliebene Container halten die anderen Dienste des Projekts nicht auf
            foreach (var target in targets.Where(t => missing.Contains(t.Service)))
            {
                var reason = $"{target.Name}: service {target.Service} is not in {string.Join(", ", compose.ConfigFiles)} (removed or renamed). "
                    + "The container was not changed; remove it if it is no longer needed.";
                log($"[agent] {reason}");
                results.Add(new TargetResult(target.Name, false, "", SkipReason: reason));
            }

            targets = targets.Where(t => !missing.Contains(t.Service)).ToList();
            if (!pulled)
            {
                return AllFailed($"Pulling the image for {Label()} failed (see log). The container was not changed.");
            }
        }

        var start = Services(targets.Where(t => t.Running));
        var create = Services(targets.Where(t => !t.Running)).Except(start).ToList();
        if (start.Count > 0)
        {
            log($"$ {shown} up -d --no-deps {string.Join(' ', start)}");
            if (await ProcessRunner.RunStreamingAsync(command[0], [.. baseArgs, "up", "-d", "--no-deps", .. start], UpTimeout, log, ct, workDir) != 0)
            {
                return AllFailed($"Recreating {Label()} failed (see log).");
            }
        }

        if (create.Count > 0)
        {
            log($"$ {shown} up --no-start --no-deps {string.Join(' ', create)}");
            if (await ProcessRunner.RunStreamingAsync(command[0], [.. baseArgs, "up", "--no-start", "--no-deps", .. create], UpTimeout, log, ct, workDir) != 0)
            {
                return AllFailed($"Recreating {Label()} failed (see log).");
            }
        }

        // Laufen die Dienste wieder? (Healthcheck abwarten, falls vorhanden)
        var after = new Dictionary<string, ContainerState?>();
        var deadline = DateTime.UtcNow + StartWait;
        while (true)
        {
            foreach (var target in targets)
            {
                after[target.Name] = await InspectAsync(target.Name, ct)
                    ?? (FindRenamed(project, target, await DockerRecipes.ProjectContainersAsync(compose.Project, ct)) is { } renamed ? ToState(renamed) : null);
            }

            var waiting = targets.Any(t => t.Running && after[t.Name] is { Status: "running", Health: "starting" } or { Status: "restarting" or "created" });
            if (!waiting || DateTime.UtcNow >= deadline)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(3), ct);
        }

        foreach (var target in targets)
        {
            var state = after[target.Name];
            if (state is null || target.Running && (state.Status != "running" || state.Health == "unhealthy"))
            {
                if (state is not null)
                {
                    await ShowLogsAsync(state.Name, log);
                }

                var error = state is null
                    ? $"{target.Name} is missing after the update."
                    : $"{target.Name} is not running after the update (state {state.Status}{(state.Health is { } h ? $", health {h}" : "")}).";
                log($"[agent] {error}");
                results.Add(new TargetResult(target.Name, false, "", error));
                continue;
            }

            var summary = Describe(target, state, built.Contains(target.Name));
            log($"[agent] {summary}");
            results.Add(new TargetResult(target.Name, state.ImageId != target.ImageId, summary));
        }

        return results;
    }

    private static string Describe(UpdateTarget target, ContainerState after, bool rebuilt)
    {
        var tail = (!target.Running ? " (left stopped)" : after.Health == "starting" ? " (health check still starting)" : "")
            + (after.Name != target.Name ? $", now named {after.Name}" : "");
        var running = target.Running ? " and running" : "";
        if (after.ImageId != target.ImageId)
        {
            return rebuilt
                ? $"{target.Name} rebuilt on the current base image{running}{tail}."
                : $"{target.Name} updated to the current image of {after.Image}{running}{tail}.";
        }

        var isRunning = target.Running ? ", container is running" : "";
        return rebuilt
            ? $"{target.Name}: rebuild produced the same image{isRunning}{tail}."
            : $"{target.Name}: image was already current{isRunning}{tail}.";
    }

    /// <summary>Image stammt aus keiner Registry (keine RepoDigests), also selbst gebaut.</summary>
    private static async Task<bool> IsLocalImageAsync(string? imageId, CancellationToken ct)
    {
        if (imageId is null)
        {
            return false;
        }

        var digests = await ProcessRunner.RunAsync("docker", ["image", "inspect", "--format", "{{json .RepoDigests}}", imageId], ShortTimeout, ct);
        return digests.Success && DockerInventory.ParseImageDigests($"x|{digests.StandardOutput.Trim()}").GetValueOrDefault("x") is { Count: 0 };
    }

    private sealed record ContainerState(string Name, string Image, string? ImageId, string Status, string? Health, ComposeInfo? Compose);

    private static async Task<ContainerState?> InspectAsync(string name, CancellationToken ct)
    {
        // Mit dem angefragten Namen: docker inspect nimmt auch IDs, verglichen wird später der Name des Auftrags
        return await DockerInventory.InspectAsync([name], ShortTimeout, ct) is [var c] ? ToState(c) with { Name = name } : null;
    }

    private static ContainerState ToState(ContainerReport c) => new(c.Name, c.Image, c.ImageId, c.State ?? "", c.Health, c.Compose);
}
