using AIOPatcher.Agent;
using AIOPatcher.Agent.Modules;
using AIOPatcher.Agent.Platforms.Docker;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;

namespace AIOPatcher.Tests;

/// <summary>Container aktualisieren: Compose-Herkunft aus Labels, Aufruf, was nicht geht.</summary>
public sealed class ContainerUpdateTests
{
    private const string ComposeLabels =
        """{"com.docker.compose.project":"shortener","com.docker.compose.service":"shlink","com.docker.compose.project.working_dir":"/opt/shortener","com.docker.compose.project.config_files":"/opt/shortener/docker-compose.yml,override.yml","maintainer":"a|b"}""";

    [Fact]
    public void Inventory_ReadsComposeLabels_EvenWithPipesInLabels()
    {
        var output = $$$"""
            [
              {"Name":"/shortener_shlink_1","Image":"sha256:abc","State":{"Status":"running"},"Config":{"Image":"shlinkio/shlink:stable","Labels":{{{ComposeLabels}}}}},
              {"Name":"/jellyfin","Image":"sha256:def","State":{"Status":"running"},"Config":{"Image":"jellyfin/jellyfin:latest","Labels":null}},
              {"Name":"/goskiraorg_database_1","Image":"sha256:91a5024e053f","State":{"Status":"running"},"Config":{"Image":"91a5024e053f"}}
            ]
            """;
        var containers = DockerInventory.ParseInspect(output, path => path.StartsWith("/opt/shortener/", StringComparison.Ordinal));

        var shlink = containers[0].Compose!;
        Assert.Equal(("shortener", "shlink", "/opt/shortener"), (shlink.Project, shlink.Service, shlink.WorkingDir));
        Assert.Equal(["/opt/shortener/docker-compose.yml", "/opt/shortener/override.yml"], shlink.ConfigFiles); // relativ → im Projektordner
        Assert.True(shlink.FilesFound);
        Assert.Null(containers[1].Compose); // docker run
        Assert.Null(containers[2].Compose); // ohne Labels
        Assert.Equal(("91a5024e053f", "running"), (containers[2].Image, containers[2].State)); // nur Image-ID: trotzdem dabei
    }

    [Fact]
    public void Update_Arguments_And_Blockers()
    {
        var compose = new ComposeInfo("shortener", "shlink", "/opt/shortener", ["/opt/shortener/docker-compose.yml"], true);
        Assert.Equal(["-p", "shortener", "--project-directory", "/opt/shortener", "-f", "/opt/shortener/docker-compose.yml"], DockerUpdater.ProjectArguments(compose));
        Assert.Null(DockerUpdater.NotUpdatable(compose));

        Assert.Contains("Portainer", DockerUpdater.NotUpdatable(new ComposeInfo("app", "web", "/data/compose/12", ["/data/compose/12/docker-compose.yml"], false)));
        Assert.Contains("not found", DockerUpdater.NotUpdatable(compose with { FilesFound = false, ConfigFiles = ["/srv/gone.yml"] }));

        Assert.True(DockerUpdater.IsValidName("goskiraorg_database_1"));
        Assert.False(DockerUpdater.IsValidName("-rm"));
        Assert.False(DockerUpdater.IsValidName("a b"));
    }

    [Fact]
    public void Policy_LikeProgramUpdates()
    {
        Assert.Null(DockerModule.PolicyRejects(new AgentPolicy()));
        Assert.NotNull(DockerModule.PolicyRejects(new AgentPolicy(AllowAppUpdates: false)));
        Assert.NotNull(DockerModule.PolicyRejects(new AgentPolicy(AllowPatch: PatchPermission.Security)));
        Assert.NotNull(DockerModule.PolicyRejects(new AgentPolicy(AllowPatch: PatchPermission.None))); // lokaler Test-Agent
    }

    [Theory]
    [InlineData(null, null, false, null, "agent")]                                 // älterer Agent meldet nicht, ob es geht
    [InlineData(null, null, false, null, null, false, RecreateState.Ok)]
    [InlineData(null, null, false, null, "self", false, RecreateState.Self)]
    [InlineData(null, null, false, null, "managed:Kubernetes", false, "managed:Kubernetes")]
    [InlineData("app", "web", true, "/srv/app/compose.yml", null)]
    [InlineData("app", "web", false, "/data/compose/3/docker-compose.yml", "portainer")]
    [InlineData("app", "web", false, "/srv/gone.yml", "noFile")]
    [InlineData("app", "web", true, "/srv/app/compose.yml", "noService", true)]
    public void Server_UpdateBlocker(string? project, string? service, bool found, string? files, string? expected, bool serviceMissing = false, string? recreate = null)
    {
        var container = new ContainerInfo
        {
            Name = "x", Image = "nginx", ComposeProject = project, ComposeService = service, ComposeFilesFound = found, ComposeFiles = files, ComposeServiceMissing = serviceMissing,
            Recreate = recreate,
        };
        Assert.Equal(expected, container.UpdateBlocker);
    }

    [Fact]
    public void UpdateMany_GroupsByProject_KeepsStoppedStopped_SkipsWithoutComposeFile()
    {
        var cloud = new ComposeInfo("cloud", "app", "/srv/cloud", ["/srv/cloud/compose.yml"], true);
        var kuma = new ComposeInfo("kuma", "uptime-kuma", "/srv/kuma", ["/srv/kuma/compose.yml"], true);
        var (projects, standalone, skipped) = DockerUpdater.Plan(
        [
            ("cloud-app-1", cloud, "running", "sha256:a", "nextcloud"),
            ("uptime-kuma", kuma, "running", "sha256:k", "louislam/uptime-kuma"),
            ("cloud-db-1", cloud with { Service = "db" }, "exited", "sha256:d", "mariadb"),
            ("cloud-app-2", cloud, "running", "sha256:a", "nextcloud"), // skaliert: gleicher Dienst
            ("minecraft", new ComposeInfo("mc", "server", "/srv/mc", ["/srv/mc/compose.yml"], false), "exited", null, "itzg/minecraft-server"),
            ("standalone", null, "running", null, "nginx"),
            ("cloud-app-1", cloud, "running", "sha256:a", "nextcloud"), // doppelt genannt
        ]);

        Assert.Equal(["cloud", "kuma"], projects.Select(p => p.Compose.Project));
        var c = projects[0];
        Assert.Equal(["cloud-app-1", "cloud-db-1", "cloud-app-2"], c.Targets.Select(t => t.Name));
        Assert.Equal(["app"], DockerUpdater.Services(c.Targets.Where(t => t.Running)));
        Assert.Equal(["db"], DockerUpdater.Services(c.Targets.Where(t => !t.Running))); // gestoppt: up --no-start
        Assert.Equal(["standalone"], standalone); // docker run: legt DockerStandalone neu an
        Assert.Equal(["minecraft"], skipped.Select(s => s.Name));
        Assert.Contains("not found", skipped[0].Reason);

        Assert.True(DockerUpdater.WasRunning("paused"));
        Assert.False(DockerUpdater.WasRunning("created"));
    }

    /// <summary>Compose wie echt: kennt es einen Dienst nicht, bricht es ab und nennt nur den ersten fehlenden.</summary>
    private static Func<IReadOnlyList<string>, Action<string>, Task<int>> FakeCompose(List<string> calls, params string[] known) => (services, onLine) =>
    {
        calls.Add(string.Join(' ', services));
        onLine("time=\"2026-12-14T12:03:21+01:00\" level=warning msg=\"docker-compose.yml: the attribute `version` is obsolete\"");
        if (services.FirstOrDefault(s => !known.Contains(s)) is { } first)
        {
            onLine($"no such service: {first}");
            return Task.FromResult(1);
        }

        return Task.FromResult(0);
    };

    [Fact]
    public async Task Pull_LeavesOutServicesMissingInComposeFile_AndUpdatesTheRest()
    {
        // is_javadoc: "nginx" steht nicht mehr in der Compose-Datei, "client" schon
        var calls = new List<string>();
        var (success, missing) = await DockerUpdater.RunForKnownServicesAsync(["client", "nginx"], FakeCompose(calls, "client"));
        Assert.True(success);
        Assert.Equal(["nginx"], missing);
        Assert.Equal(["client nginx", "client"], calls);

        // Mehrere fehlen: Compose nennt sie nacheinander
        calls.Clear();
        (success, missing) = await DockerUpdater.RunForKnownServicesAsync(["a", "web", "b"], FakeCompose(calls, "web"));
        Assert.True(success);
        Assert.Equal(["a", "b"], missing);
        Assert.Equal(["a web b", "web b", "web"], calls);

        // Keiner mehr da (invoiceplane): kein Aufruf ohne Dienste, der würde das ganze Projekt ziehen
        calls.Clear();
        (success, missing) = await DockerUpdater.RunForKnownServicesAsync(["mariadb_10_4"], FakeCompose(calls));
        Assert.True(success);
        Assert.Equal(["mariadb_10_4"], missing);
        Assert.Equal(["mariadb_10_4"], calls);
    }

    [Theory]
    [InlineData("Error response from daemon: pull access denied for foo")]
    [InlineData("no such service: other")] // nicht angefragt: nicht endlos wiederholen
    public async Task Pull_OtherErrors_StayFailures(string line)
    {
        var calls = 0;
        var (success, missing) = await DockerUpdater.RunForKnownServicesAsync(["web"], (_, onLine) =>
        {
            calls++;
            onLine(line);
            return Task.FromResult(1);
        });
        Assert.False(success);
        Assert.Empty(missing);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Pull_UnderstandsOtherSpellings()
    {
        foreach (var line in new[] { "ERROR: No such service: web", "no such service: web: not found", "no such service: \"web\"" })
        {
            var (success, missing) = await DockerUpdater.RunForKnownServicesAsync(["web"], (_, onLine) =>
            {
                onLine(line);
                return Task.FromResult(1);
            });
            Assert.True(success);
            Assert.Equal(["web"], missing);
        }
    }

    [Fact]
    public void Update_FindsContainerRenamedByCompose()
    {
        var compose = new ComposeInfo("is_javadoc", "client", "/srv/is_javadoc", ["/srv/is_javadoc/docker-compose.yml"], true);
        ContainerReport C(string name, string service) => new(name, "nginx", "sha256:new", null, "created", compose with { Service = service });
        DockerUpdater.ProjectPlan Plan(params string[] names) => new(compose, names.Select(n => new DockerUpdater.UpdateTarget(n, "client", false)).ToList());

        // Compose v1 → v2: Unterstriche werden zu Bindestrichen, auch bei mehreren Containern eines Dienstes
        var scaled = Plan("is_javadoc_client_1", "is_javadoc_client_2");
        ContainerReport[] after = [C("is_javadoc_nginx_1", "nginx"), C("is_javadoc-client-1", "client"), C("is_javadoc-client-2", "client")];
        Assert.Equal("is_javadoc-client-2", DockerUpdater.FindRenamed(scaled, scaled.Targets[1], after)?.Name);

        // container_name inzwischen gesetzt: der einzige Container des Dienstes
        var one = Plan("is_javadoc_client_1");
        Assert.Equal("javadoc", DockerUpdater.FindRenamed(one, one.Targets[0], [C("javadoc", "client")])?.Name);

        // Wirklich weg, oder bei skaliertem Dienst nicht eindeutig: fehlt
        Assert.Null(DockerUpdater.FindRenamed(one, one.Targets[0], [C("is_javadoc_nginx_1", "nginx")]));
        Assert.Null(DockerUpdater.FindRenamed(scaled, scaled.Targets[1], [C("is_javadoc-client-1", "client")]));
    }

    [Fact]
    public void UpdateMany_Summary()
    {
        Assert.Equal("Containers: 3 updated, 1 already current, 1 skipped (minecraft), 1 failed (db).",
            DockerUpdater.Summarize(3, 1, ["minecraft"], ["db"]));
        Assert.Equal("Containers: 7 skipped (a, b, c, d, e +2).", DockerUpdater.Summarize(0, 0, ["a", "b", "c", "d", "e", "f", "g"], []));
    }

    [Fact]
    public void Server_UpdateAll_SelectsNewImages_PerStack()
    {
        var recipe = new AIOPatcher.Server.Endpoints.HostEndpoints.ContainerRecipeDto("mailcow", "update.sh", "mailcow", null, null, true);
        AIOPatcher.Server.Endpoints.HostEndpoints.ContainerDto C(string name, string? compose, bool update, string? blocker = null,
            AIOPatcher.Server.Endpoints.HostEndpoints.ContainerRecipeDto? r = null) =>
            new(name, "img", "running", update && blocker is null && r is null, null, null, false, Compose: compose, UpdateBlocker: blocker, Recipe: r, NewImage: update,
                Cleanup: blocker is "noFile" ? blocker : null);
        var containers = new[]
        {
            C("jellyfin", "jellyfin/jellyfin", true),
            C("kuma", "kuma/uptime-kuma", true),
            C("db", "cloud/db", false),
            C("minecraft", "mc/server", true, "noFile"),
            C("postfix", "mailcow/postfix", true, r: recipe),
            C("player", "media/player", true, "portainer"),
            C("uptime", null, true),
        };

        var (all, skipped) = AIOPatcher.Server.Endpoints.HostEndpoints.UpdateAllSelection(containers, null);
        Assert.Equal(["jellyfin", "kuma", "uptime"], all);
        Assert.Equal([("postfix", "recipe"), ("player", "portainer")], skipped.Select(s => (s.Name, s.Reason)));

        var (stack, _) = AIOPatcher.Server.Endpoints.HostEndpoints.UpdateAllSelection(containers, "kuma");
        Assert.Equal(["kuma"], stack);
    }
}
