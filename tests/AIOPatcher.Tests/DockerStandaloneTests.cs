using System.Text.Json.Nodes;
using AIOPatcher.Agent.Platforms.Docker;
using AIOPatcher.Contracts;

namespace AIOPatcher.Tests;

/// <summary>
/// Container ohne Compose aktualisieren: Konfiguration vollständig übernehmen, vom Image Geerbtes nicht festschreiben, bei
/// Fehlern zurück zum alten Container. Docker selbst ist durch <see cref="FakeDocker"/> ersetzt.
/// </summary>
public sealed class DockerStandaloneTests
{
    private static readonly string OldId = new('a', 64);
    private const string HostName = "dockerhost";

    private static JsonObject Json(string json) => JsonNode.Parse(json)!.AsObject();

    private static JsonObject OldImage() => Json("""
        {"Id":"sha256:old","Os":"linux","Architecture":"amd64","RepoDigests":["app@sha256:1"],
         "Config":{"Env":["PATH=/usr/bin","APP_VERSION=1.0"],"Cmd":["serve"],"Entrypoint":["/entry.sh"],"WorkingDir":"/app","User":"app",
           "ExposedPorts":{"80/tcp":{},"443/tcp":{}},"Volumes":{"/data":{}},"Labels":{"version":"1.0","vendor":"acme"},"StopSignal":"SIGQUIT",
           "Healthcheck":{"Test":["CMD","check"],"Interval":30000000000}}}
        """);

    private static JsonObject Container() => Json($$$"""
        {"Id":"{{{OldId}}}","Name":"/web","Image":"sha256:old","RestartCount":0,
         "State":{"Status":"running","ExitCode":0},
         "Config":{"Hostname":"{{{OldId[..12]}}}","Domainname":"","User":"app","Image":"app:latest","WorkingDir":"/app","Tty":true,
           "Env":["DB_PASSWORD=geheim","PATH=/usr/bin","APP_VERSION=1.0"],"Cmd":["serve"],"Entrypoint":["/entry.sh"],
           "ExposedPorts":{"80/tcp":{},"443/tcp":{},"9000/tcp":{}},"Volumes":{"/data":{},"/cache":{}},
           "Labels":{"version":"1.0","vendor":"acme","mine":"1"},"StopSignal":"SIGQUIT","StopTimeout":42,
           "Healthcheck":{"Test":["CMD","check"],"Interval":5000000000}},
         "HostConfig":{"NetworkMode":"front","Binds":["/srv/web:/config:ro","named:/named"],"PortBindings":{"80/tcp":[{"HostIp":"","HostPort":"8080"}]},
           "RestartPolicy":{"Name":"unless-stopped","MaximumRetryCount":0},"AutoRemove":false,"CapAdd":["NET_ADMIN"],"Memory":536870912,
           "Devices":[{"PathOnHost":"/dev/ttyUSB0","PathInContainer":"/dev/ttyUSB0","CgroupPermissions":"rwm"}],
           "ContainerIDFile":"/run/web.cid","FutureOption":{"x":1}},
         "Mounts":[{"Type":"bind","Source":"/srv/web","Destination":"/config","RW":false},
           {"Type":"volume","Name":"named","Destination":"/named","RW":true},
           {"Type":"volume","Name":"0123anon","Destination":"/data","RW":true},
           {"Type":"volume","Name":"4567anon","Destination":"/cache","RW":false}],
         "NetworkSettings":{"Networks":{
           "front":{"IPAMConfig":{"IPv4Address":"10.5.0.10"},"Aliases":["{{{OldId[..12]}}}","www"],"NetworkID":"net1","IPAddress":"10.5.0.10","Gateway":"10.5.0.1","MacAddress":"02:42:0a:05:00:0a"},
           "back":{"IPAMConfig":null,"Links":null,"Aliases":["{{{OldId[..12]}}}"],"NetworkID":"net2","IPAddress":"10.6.0.3","MacAddress":"02:42:0a:06:00:03","DriverOpts":null} } } }
        """);

    private static readonly Version Api = new(1, 47);

    // --- Konfiguration -------------------------------------------------------------------------------

    [Fact]
    public void Blueprint_KeepsOwnSettings_AndLeavesInheritedOnesToTheNewImage()
    {
        var (body, _) = DockerStandalone.CreateBlueprint(Container(), OldImage(), HostName, Api);

        Assert.Equal(["DB_PASSWORD=geheim"], body["Env"]!.AsArray().Select(e => (string)e!)); // APP_VERSION käme sonst nie aus dem neuen Image
        foreach (var inherited in new[] { "Cmd", "Entrypoint", "WorkingDir", "User", "StopSignal", "Hostname" })
        {
            Assert.False(body.ContainsKey(inherited), inherited);
        }

        Assert.Equal(["mine"], body["Labels"]!.AsObject().Select(l => l.Key));
        Assert.Equal(["80/tcp", "9000/tcp"], body["ExposedPorts"]!.AsObject().Select(p => p.Key)); // veröffentlicht bzw. selbst angegeben
        Assert.Equal("""{"Interval":5000000000}""", body["Healthcheck"]!.ToJsonString()); // eigenes Intervall, Test aus dem Image
        Assert.Equal(("app:latest", 42, true), ((string)body["Image"]!, (int)body["StopTimeout"]!, (bool)body["Tty"]!));

        // HostConfig bleibt ganz, auch was der Agent nicht kennt
        var host = body["HostConfig"]!.AsObject();
        foreach (var key in new[] { "Binds", "PortBindings", "RestartPolicy", "CapAdd", "Memory", "Devices", "FutureOption" })
        {
            Assert.True(JsonNode.DeepEquals(Container()["HostConfig"]![key], host[key]), key);
        }

        Assert.False(host.ContainsKey("ContainerIDFile"));
    }

    [Fact]
    public void Blueprint_CarriesAnonymousVolumesOver()
    {
        var host = DockerStandalone.CreateBlueprint(Container(), OldImage(), HostName, Api).Body["HostConfig"]!;
        Assert.Equal("""[{"Type":"volume","Source":"0123anon","Target":"/data"},{"Type":"volume","Source":"4567anon","Target":"/cache","ReadOnly":true}]""",
            host["Mounts"]!.ToJsonString()); // benannte und Ordner stehen schon in Binds

        // "--mount type=volume,dst=/data" ohne Namen: Quelle ergänzen statt ein zweites Mal einhängen
        var container = Container();
        container["HostConfig"]!["Mounts"] = JsonNode.Parse("""[{"Type":"volume","Target":"/data/"}]""");
        container["Mounts"]!.AsArray().RemoveAt(3);
        Assert.Equal("""[{"Type":"volume","Target":"/data/","Source":"0123anon"}]""",
            DockerStandalone.CreateBlueprint(container, OldImage(), HostName, Api).Body["HostConfig"]!["Mounts"]!.ToJsonString());
    }

    [Fact]
    public void Blueprint_Networks_KeepStaticIpAndAliases_NotAssignedAddresses()
    {
        var (body, extra) = DockerStandalone.CreateBlueprint(Container(), OldImage(), HostName, Api);
        Assert.Equal("""{"EndpointsConfig":{"front":{"IPAMConfig":{"IPv4Address":"10.5.0.10"},"Aliases":["www"]}}}""", body["NetworkingConfig"]!.ToJsonString());
        var (network, endpoint) = Assert.Single(extra); // zweites Netz wird danach verbunden
        Assert.Equal(("back", "{}"), (network, endpoint.ToJsonString()));

        // Standardnetz ohne eigene Angaben: nichts festlegen, alte Links umschreiben
        var simple = Container();
        simple["HostConfig"]!["NetworkMode"] = "default";
        simple["HostConfig"]!["Links"] = new JsonArray("/db:/web/database");
        simple["NetworkSettings"] = Json("""{"Networks":{"bridge":{"IPAMConfig":null,"Aliases":null,"MacAddress":"02:42:ac:11:00:02"}}}""");
        (body, extra) = DockerStandalone.CreateBlueprint(simple, OldImage(), HostName, Api);
        Assert.False(body.ContainsKey("NetworkingConfig"));
        Assert.Equal("default", (string)body["HostConfig"]!["NetworkMode"]!);
        Assert.Equal("""["db:database"]""", body["HostConfig"]!["Links"]!.ToJsonString());
        Assert.Empty(extra);

        // Eigene MAC-Adresse bleibt
        simple["NetworkSettings"]!["Networks"]!["bridge"]!["MacAddress"] = "de:ad:be:ef:00:01";
        (body, _) = DockerStandalone.CreateBlueprint(simple, OldImage(), HostName, Api);
        Assert.Equal("""{"bridge":{"MacAddress":"de:ad:be:ef:00:01"}}""", body["NetworkingConfig"]!["EndpointsConfig"]!.ToJsonString());
        Assert.Equal("bridge", (string)body["HostConfig"]!["NetworkMode"]!);
    }

    [Theory]
    [InlineData("host", HostName)]
    [InlineData("container:bbbbbbbbbbbb", "gluetun")]
    public void Blueprint_SharedNetwork_HasNoHostnameAndNoEndpoints(string mode, string hostname)
    {
        var container = Container();
        container["HostConfig"]!["NetworkMode"] = mode;
        container["HostConfig"]!["PortBindings"] = new JsonObject();
        container["Config"]!["Hostname"] = hostname;
        container["Config"]!["ExposedPorts"] = JsonNode.Parse("""{"80/tcp":{},"443/tcp":{}}""");
        var (body, extra) = DockerStandalone.CreateBlueprint(container, OldImage(), HostName, Api);
        Assert.False(body.ContainsKey("Hostname"));
        Assert.False(body.ContainsKey("ExposedPorts")); // Docker lehnt beides mit "container:" ab
        Assert.False(body.ContainsKey("NetworkingConfig"));
        Assert.Empty(extra);
    }

    [Theory]
    // Container: Entrypoint, Cmd → erwartet: Entrypoint, Cmd ("-" = kommt aus dem Image)
    [InlineData("""["/entry.sh"]""", """["serve"]""", "-", "-")]
    [InlineData("""["/entry.sh"]""", """["debug"]""", "-", """["debug"]""")]
    [InlineData("""["/mine.sh"]""", """["serve"]""", """["/mine.sh"]""", """["serve"]""")]
    [InlineData("""["/entry.sh"]""", "null", """["/entry.sh"]""", "null")] // eigener Entrypoint ohne Cmd: "serve" nicht wieder einschleppen
    [InlineData("null", """["sh"]""", """[""]""", """["sh"]""")] // --entrypoint ""
    public void Blueprint_EntrypointAndCmd_LikeDockerMergesThem(string entrypoint, string cmd, string expectedEntrypoint, string expectedCmd)
    {
        var container = Container();
        container["Config"]!["Entrypoint"] = JsonNode.Parse(entrypoint);
        container["Config"]!["Cmd"] = JsonNode.Parse(cmd);
        var (body, _) = DockerStandalone.CreateBlueprint(container, OldImage(), HostName, Api);
        Assert.Equal((expectedEntrypoint, expectedCmd), (Shown("Entrypoint"), Shown("Cmd")));

        string Shown(string key) => !body.ContainsKey(key) ? "-" : body[key]?.ToJsonString() ?? "null";
    }

    // --- Was nicht angefasst wird --------------------------------------------------------------------

    [Fact]
    public void Assess_OnlyWhatCanBeRebuiltSafely()
    {
        var number = 0;
        JsonObject C(string name, string image = "nginx:latest", string host = "{}", string labels = "{}", string? id = null) => Json(
            $$$"""{"Id":"{{{id ?? (++number).ToString("x2").PadLeft(64, 'c')}}}","Name":"/{{{name}}}","Image":"sha256:91a5024e053f00","Config":{"Image":"{{{image}}}","Labels":{{{labels}}}},"HostConfig":{{{host}}}}""");
        var vpn = new string('d', 64);
        JsonObject[] all =
        [
            C("plain"),
            C("compose", labels: """{"com.docker.compose.project":"p","com.docker.compose.service":"s"}"""),
            C("temp", host: """{"AutoRemove":true}"""),
            C("digest", "nginx@sha256:abc"),
            C("imageid", "91a5024e053f"),
            C("swarm", labels: """{"com.docker.swarm.task.id":"x"}"""),
            C("k8s_pod"),
            C("dashboard", "ghcr.io/example/aiopatcher-server:latest"),
            C("vpn", id: vpn),
            C("behind-vpn", host: $$"""{"NetworkMode":"container:{{vpn}}"}"""),
            C("orphan", host: $$"""{"NetworkMode":"container:{{new string('e', 64)}}"}"""),
            C("db"),
            C("linked", host: """{"Links":["/db:/linked/db"]}"""),
            C("plain.aiopatcher-old"),
        ];

        Assert.Equal(new Dictionary<string, string>
        {
            ["plain"] = "ok", ["temp"] = "autoRemove", ["digest"] = "pinned", ["imageid"] = "pinned", ["swarm"] = "managed:Docker Swarm", ["k8s_pod"] = "managed:Kubernetes",
            ["dashboard"] = "self", ["vpn"] = "dependents", ["behind-vpn"] = "ok", ["orphan"] = "partnerGone", ["db"] = "dependents", ["linked"] = "ok",
            ["plain.aiopatcher-old"] = "backup",
        }, DockerStandalone.Assess(all, HostName, engine: true));
        Assert.All(DockerStandalone.Assess(all, HostName, engine: false).Values, v => Assert.Equal("noEngine", v));

        // Der Agent läuft selbst im Container: Rechnername = kurze ID
        Assert.Equal("self", DockerStandalone.Blocker(all[0], all, ((string)all[0]["Id"]!)[..12]));
        Assert.Empty(DockerStandalone.Parse("Error: No such object"));
        Assert.Contains("Kubernetes", DockerStandalone.Reason("managed:Kubernetes"));
    }

    [Fact]
    public void Engine_UsesOnlyLocalSockets()
    {
        Assert.Equal("/run/user/1000/docker.sock", DockerEngine.SocketPath("unix:///run/user/1000/docker.sock"));
        Assert.Null(DockerEngine.SocketPath("tcp://10.0.0.5:2375"));
        Assert.Null(DockerEngine.SocketPath("ssh://root@host"));
    }

    // --- Ablauf --------------------------------------------------------------------------------------

    /// <summary>Docker im Kleinen: Container nach ID, Namen eindeutig, protokolliert jede Änderung.</summary>
    private sealed class FakeDocker : IDockerEngine
    {
        public readonly Dictionary<string, JsonObject> Containers = [];
        public readonly List<string> Calls = [];
        public string LatestImage = "sha256:new";

        /// <summary>Aufrufe, die mit diesem Anfang scheitern (je Text einmal).</summary>
        public readonly List<string> FailOn = [];

        /// <summary>Zustand des neuen Containers bei der n-ten Abfrage nach dem Start.</summary>
        public Func<int, (string Status, string? Health, int Restarts)> NewState = _ => ("running", null, 0);
        public Action<string>? OnCall;
        private int _polls;

        public Version ApiVersion => Api;
        public string? Architecture { get; init; } = "amd64";

        public JsonObject? ByName(string name) => Containers.Values.FirstOrDefault(c => (string)c["Name"]! == "/" + name);

        public static string StatusOf(JsonObject? c) => (string?)c?["State"]?["Status"] ?? "missing";

        public Task<JsonNode?> GetAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (path.StartsWith("containers/json", StringComparison.Ordinal))
            {
                return Task.FromResult<JsonNode?>(new JsonArray(Containers.Keys.Select(id => (JsonNode)new JsonObject { ["Id"] = id }).ToArray()));
            }

            var parts = path.Split('/');
            if (parts[0] == "containers")
            {
                var container = Containers.GetValueOrDefault(parts[1]) ?? ByName(parts[1]);
                if (container is not null && (string)container["Image"]! == "sha256:new" && StatusOf(container) != "created")
                {
                    var (status, health, restarts) = NewState(++_polls);
                    container["State"] = new JsonObject { ["Status"] = status, ["ExitCode"] = status == "exited" ? 1 : 0 };
                    if (health is not null)
                    {
                        container["State"]!["Health"] = new JsonObject { ["Status"] = health };
                    }

                    container["RestartCount"] = restarts;
                }

                return Task.FromResult(container?.DeepClone());
            }

            return Task.FromResult<JsonNode?>(parts[0] switch
            {
                "images" when path == "images/sha256:old/json" => OldImage(),
                "images" => new JsonObject { ["Id"] = LatestImage },
                _ => new JsonObject(), // Netzwerke gibt es
            });
        }

        public Task<JsonNode?> PostAsync(string path, JsonObject? body, TimeSpan timeout, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var parts = path.Split('/', '?');
            var who = parts[1] == OldId ? "old" : parts[1] == "create" ? "" : parts[0] == "networks" ? parts[1] : "new";
            var query = path.Contains('?') ? Uri.UnescapeDataString(path[(path.IndexOf('?') + 1)..]) : "";
            var call = string.Join(' ', new[] { parts[1] == "create" ? "create" : parts[2], who, query.Replace("name=", "", StringComparison.Ordinal) }.Where(p => p.Length > 0));
            Calls.Add(call);
            OnCall?.Invoke(call);
            ct.ThrowIfCancellationRequested();
            if (FailOn.FirstOrDefault(f => call.StartsWith(f, StringComparison.Ordinal)) is { } fail)
            {
                FailOn.Remove(fail);
                throw new DockerEngineException($"{fail} refused", 500);
            }

            switch (parts[1] == "create" ? "create" : parts[2])
            {
                case "create":
                    var name = query["name=".Length..].Split('&')[0];
                    Assert.Null(ByName(name));
                    var id = new string('b', 64);
                    Containers[id] = new JsonObject
                    {
                        ["Id"] = id, ["Name"] = "/" + name, ["Image"] = "sha256:new", ["RestartCount"] = 0, ["State"] = new JsonObject { ["Status"] = "created" }, ["Config"] = body!.DeepClone(),
                    };
                    return Task.FromResult<JsonNode?>(new JsonObject { ["Id"] = id });
                case "rename":
                    Assert.Null(ByName(query["name=".Length..]));
                    Containers[parts[1]]["Name"] = "/" + query["name=".Length..];
                    break;
                case "stop":
                    Containers[parts[1]]["State"] = new JsonObject { ["Status"] = "exited" };
                    break;
                case "start":
                    Containers[parts[1]]["State"] = new JsonObject { ["Status"] = "running" };
                    break;
            }

            return Task.FromResult<JsonNode?>(null);
        }

        public Task DeleteAsync(string path, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Contains("v=false", path); // nie Volumes mitlöschen
            var id = path.Split('/', '?')[1];
            Calls.Add($"delete {(id == OldId ? "old" : "new")}");
            if (FailOn.Remove(Calls[^1]))
            {
                throw new DockerEngineException($"{Calls[^1]} refused", 500);
            }

            Containers.Remove(id);
            return Task.CompletedTask;
        }
    }

    private static FakeDocker Docker(string status = "running")
    {
        var docker = new FakeDocker();
        docker.Containers[OldId] = Container();
        docker.Containers[OldId]["State"]!["Status"] = status;
        return docker;
    }

    private static async Task<(DockerUpdater.TargetResult Result, List<string> Log)> Update(FakeDocker docker, bool pullWorks = true, CancellationToken ct = default, List<string?>? platforms = null)
    {
        var log = new List<string>();
        var tools = new DockerStandalone.Tools((_, platform, _) =>
        {
            platforms?.Add(platform);
            return Task.FromResult(pullWorks);
        }, _ =>
        {
            log.Add("(container log)");
            return Task.CompletedTask;
        }, (_, token) => token.IsCancellationRequested ? Task.FromCanceled(token) : Task.CompletedTask, HostName);
        return (await DockerStandalone.UpdateAsync(docker, "web", tools, log.Add, ct), log);
    }

    [Fact]
    public async Task Update_CreatesFirst_ThenSwaps_AndRemovesTheOldOneLast()
    {
        var docker = Docker();
        var (result, log) = await Update(docker);
        Assert.Equal((true, "web updated to the current image of app:latest and running.", null, null), (result.Changed, result.Summary, result.Error, result.SkipReason));
        Assert.Equal(["create web.aiopatcher-new", "connect back", "stop old", "rename old web.aiopatcher-old", "rename new web", "start new", "delete old"], docker.Calls);
        Assert.Equal("sha256:new", (string)Assert.Single(docker.Containers.Values)["Image"]!);
        Assert.DoesNotContain(log, l => l.Contains("geheim")); // Passwörter aus der Umgebung nicht ins Log
    }

    [Fact]
    public async Task Update_StoppedStaysStopped()
    {
        var docker = Docker("exited");
        var (result, _) = await Update(docker);
        Assert.Equal("web updated to the current image of app:latest (left stopped).", result.Summary);
        Assert.Equal(["create web.aiopatcher-new", "connect back", "rename old web.aiopatcher-old", "rename new web", "delete old"], docker.Calls);
        Assert.Equal("created", FakeDocker.StatusOf(docker.ByName("web")));
    }

    [Fact]
    public async Task Update_AlreadyCurrent_ChangesNothing()
    {
        var docker = Docker();
        docker.LatestImage = "sha256:old";
        var (result, _) = await Update(docker);
        Assert.Equal((false, null), (result.Changed, result.Error));
        Assert.Empty(docker.Calls);
    }

    [Fact]
    public async Task Update_PullFails_ChangesNothing()
    {
        var docker = Docker();
        var (result, _) = await Update(docker, pullWorks: false);
        Assert.Contains("was not changed", result.Error);
        Assert.Empty(docker.Calls);
    }

    [Theory]
    [InlineData("create", false)]
    [InlineData("connect", false)]
    [InlineData("stop", true)]
    [InlineData("rename old", true)]
    [InlineData("rename new", true)]
    [InlineData("start new", true)]
    public async Task Update_AnyStepFails_OldContainerIsBack(string step, bool touched)
    {
        var docker = Docker();
        docker.FailOn.Add(step);
        var (result, _) = await Update(docker);
        Assert.Contains($"{step} refused", result.Error);
        Assert.Contains("The old container is back and running.", result.Error);
        var only = Assert.Single(docker.Containers.Values);
        Assert.Equal((OldId, "/web", "running"), ((string)only["Id"]!, (string)only["Name"]!, FakeDocker.StatusOf(only)));
        Assert.Equal(touched, docker.Calls.Contains("stop old")); // Docker lehnt die Konfiguration ab: der alte lief durch
    }

    [Theory]
    [InlineData("exited", null, 0, "stopped right away")]
    [InlineData("running", "unhealthy", 0, "unhealthy")]
    [InlineData("restarting", null, 3, "does not stay up")]
    public async Task Update_NewContainerDoesNotWork_RollsBack(string status, string? health, int restarts, string expected)
    {
        var docker = Docker();
        docker.NewState = _ => (status, health, restarts);
        var (result, log) = await Update(docker);
        Assert.Contains(expected, result.Error);
        Assert.Contains("(container log)", log);
        Assert.Equal(OldId, (string)Assert.Single(docker.Containers.Values)["Id"]!);
        Assert.Equal("running", FakeDocker.StatusOf(docker.ByName("web")));
    }

    [Fact]
    public async Task Update_WaitsUntilItStaysUp()
    {
        // Ein Neustart zu Beginn (wartet z. B. auf die Datenbank) ist in Ordnung, ein Healthcheck darf sich Zeit lassen
        var docker = Docker();
        var polls = 0;
        docker.NewState = n => { polls = n; return n < 3 ? ("restarting", null, 1) : ("running", null, 1); };
        Assert.Null((await Update(docker)).Result.Error);
        Assert.InRange(polls, 7, 9); // 10 Sekunden am Stück

        docker = Docker();
        docker.NewState = _ => ("running", "starting", 0);
        Assert.EndsWith("and running (health check still starting).", (await Update(docker)).Result.Summary);
        Assert.Equal(TimeSpan.FromMinutes(5), DockerStandalone.HealthWait(Json("""{"State":{"Health":{}},"Config":{"Healthcheck":{"StartPeriod":600000000000}}}""")));
        Assert.Equal(TimeSpan.FromSeconds(60), DockerStandalone.HealthWait(Json("""{"State":{},"Config":{}}""")));
    }

    [Fact]
    public async Task Update_Cancelled_StillRollsBack()
    {
        var docker = Docker();
        using var cts = new CancellationTokenSource();
        docker.OnCall = call =>
        {
            if (call == "start new")
            {
                cts.Cancel();
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Update(docker, ct: cts.Token));
        Assert.Equal((OldId, "running"), ((string)Assert.Single(docker.Containers.Values)["Id"]!, FakeDocker.StatusOf(docker.ByName("web"))));
    }

    [Fact]
    public async Task Update_RollbackFails_SaysWhatToDo()
    {
        var docker = Docker();
        docker.FailOn.Add("start new");
        docker.OnCall = call =>
        {
            if (call == "start new")
            {
                docker.FailOn.Add("rename old web"); // erst jetzt: vorher träfe es den Schritt "… web.aiopatcher-old"
            }
        };
        var (result, _) = await Update(docker);
        Assert.Contains("docker rename web.aiopatcher-old web", result.Error);
        Assert.Equal("running", FakeDocker.StatusOf(docker.Containers[OldId])); // läuft trotzdem wieder
    }

    [Fact]
    public async Task Update_InterruptedBefore()
    {
        // Nie gestarteter Zwischenstand: weg damit
        var docker = Docker();
        docker.Containers["stale"] = Json("""{"Id":"stale","Name":"/web.aiopatcher-new","Image":"sha256:x","State":{"Status":"created"},"Config":{"Image":"app"}}""");
        Assert.Null((await Update(docker)).Result.Error);
        Assert.Single(docker.Containers);

        // Alter Stand noch da: nicht überschreiben
        docker = Docker();
        docker.Containers["backup"] = Json("""{"Id":"backup","Name":"/web.aiopatcher-old","Image":"sha256:x","State":{"Status":"exited"},"Config":{"Image":"app"}}""");
        Assert.Contains("interrupted", (await Update(docker)).Result.SkipReason);
        Assert.Empty(docker.Calls);
    }

    [Fact]
    public async Task Update_OtherArchitecture_KeepsThePlatform()
    {
        var platforms = new List<string?>();
        var docker = new FakeDocker { Architecture = "arm64" };
        docker.Containers[OldId] = Container();
        await Update(docker, platforms: platforms);
        Assert.Equal(["linux/amd64"], platforms);
        Assert.Contains("create web.aiopatcher-new&platform=linux/amd64", docker.Calls);
    }
}
