using System.Text.Json;
using System.Text.Json.Nodes;
using AIOPatcher.Contracts;

namespace AIOPatcher.Agent.Platforms.Docker;

/// <summary>
/// Container ohne Compose ("docker run") aktualisieren: Image ziehen, den Container mit derselben Konfiguration unter einem
/// Zwischennamen neu anlegen, erst dann den alten stoppen und die Namen tauschen. Der alte bleibt, bis der neue läuft; geht
/// etwas schief, wird er zurückbenannt und wieder gestartet. Gestoppte Container bleiben gestoppt. Volumes werden nie gelöscht,
/// anonyme hängen danach am neuen Container. Was vom alten Image stammt (Umgebung, Befehl, Labels …), wird nicht
/// festgeschrieben, sondern kommt aus dem neuen Image.
/// </summary>
public static class DockerStandalone
{
    /// <summary>Name des alten Containers während des Updates (bleibt nur stehen, wenn der Host dabei ausfällt).</summary>
    public const string OldSuffix = ".aiopatcher-old";

    /// <summary>Zwischenname des neuen Containers; unter diesem Namen wurde er nie gestartet.</summary>
    public const string NewSuffix = ".aiopatcher-new";

    private static readonly TimeSpan CallTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan Poll = TimeSpan.FromSeconds(2);

    /// <summary>So lange muss der neue Container ohne Neustart laufen, bevor der alte gelöscht wird.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(10);

    private static readonly TimeSpan MinWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan MaxWait = TimeSpan.FromMinutes(5);

    /// <summary>Container, die ein anderes Werkzeug anlegt und selbst erneuert: Label-Anfang → Name des Werkzeugs.</summary>
    private static readonly (string LabelPrefix, string Tool)[] ManagedByLabel =
    [
        ("com.docker.swarm.", "Docker Swarm"),
        ("com.docker.stack.namespace", "Docker Swarm"),
        ("io.kubernetes.", "Kubernetes"),
        ("com.hashicorp.nomad.", "Nomad"),
        ("io.hass.", "Home Assistant"),
        ("com.gitlab.gitlab-runner.", "GitLab Runner"),
        ("com.dokku.", "Dokku"),
    ];

    private static readonly (string NamePrefix, string Tool)[] ManagedByName =
    [
        ("k8s_", "Kubernetes"),
        ("nextcloud-aio-", "Nextcloud AIO"),
        ("buildx_buildkit_", "Docker Buildx"),
    ];

    // --- Beurteilung (Inventur und vor dem Update) ---------------------------------------------------

    /// <summary>
    /// Je Container ohne Compose, ob er sich sicher neu anlegen lässt: <see cref="RecreateState"/>. Compose-Container fehlen.
    /// </summary>
    /// <param name="all">"docker inspect" aller Container des Hosts (wer sich Netzwerk oder Links mit wem teilt).</param>
    /// <param name="hostName">Rechnername; läuft der Agent selbst in einem Container, ist das dessen kurze ID.</param>
    /// <param name="engine">Ist die Docker-API auf diesem Host erreichbar?</param>
    public static Dictionary<string, string> Assess(IReadOnlyList<JsonObject> all, string hostName, bool engine)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var container in all.Where(c => Name(c).Length > 0 && !IsCompose(c)))
        {
            result[Name(container)] = !engine ? RecreateState.NoEngine : Blocker(container, all, hostName) ?? RecreateState.Ok;
        }

        return result;
    }

    /// <summary>"docker inspect" (JSON-Array) als Objekte; kaputte Ausgabe ergibt eine leere Liste.</summary>
    public static List<JsonObject> Parse(string inspectJson)
    {
        try
        {
            return JsonNode.Parse(inspectJson) is JsonArray array ? array.OfType<JsonObject>().ToList() : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Warum dieser Container nicht neu angelegt wird; null = geht.</summary>
    public static string? Blocker(JsonObject container, IReadOnlyList<JsonObject> all, string hostName)
    {
        var name = Name(container);
        var id = Str(container["Id"]);
        var image = Str(container["Config"]?["Image"]);
        var host = container["HostConfig"];

        if (name.EndsWith(OldSuffix, StringComparison.Ordinal) && all.Any(c => Name(c) == name[..^OldSuffix.Length]))
        {
            return RecreateState.Backup;
        }

        if (id.Length >= 12 && hostName.Length >= 12 && id.StartsWith(hostName, StringComparison.OrdinalIgnoreCase)
            || Repository(image).Split('/')[^1].StartsWith("aiopatcher", StringComparison.OrdinalIgnoreCase))
        {
            return RecreateState.Self;
        }

        if (ManagedBy(container) is { } tool)
        {
            return RecreateState.ManagedPrefix + tool;
        }

        if (Bool(host?["AutoRemove"]))
        {
            return RecreateState.AutoRemove;
        }

        // "app@sha256:…" oder nur eine Image-ID: es gibt keinen Tag, zu dem etwas Neues erscheinen könnte
        if (image.Contains('@') || Str(container["Image"]) is { Length: > 0 } imageId && IsIdOf(image, imageId))
        {
            return RecreateState.Pinned;
        }

        // Teilt sich ein Container das Netzwerk mit diesem, hängt er an dessen ID und stünde nach dem Neuanlegen ohne da
        if (all.Any(c => c != container && DependsOn(c, name, id)))
        {
            return RecreateState.Dependents;
        }

        return SharedWith(container).Any(target => !all.Any(c => c != container && IsReference(target, c))) ? RecreateState.PartnerGone : null;
    }

    /// <summary>Verständlicher Grund für das Job-Log.</summary>
    public static string Reason(string state) => state switch
    {
        RecreateState.Backup => "This is the previous version of a container, kept because an update was interrupted. If the current one works, remove it.",
        RecreateState.Self => "This container belongs to AIOPatcher itself. Use \"Update now\" in the dashboard or aiopatcher-update on the host.",
        RecreateState.AutoRemove => "The container was started with --rm: Docker deletes it as soon as it stops, so there would be no way back if the new one fails.",
        RecreateState.Pinned => "The image is pinned (digest or image ID instead of a tag), so there is no newer version to move to.",
        RecreateState.Dependents => "Other containers use this container's network or link to it and would lose their connection. Update them together with the tool that created them.",
        RecreateState.PartnerGone => "The container shares the network of another container that no longer exists.",
        RecreateState.NoEngine => "The Docker API socket is not available on this host.",
        _ when state.StartsWith(RecreateState.ManagedPrefix, StringComparison.Ordinal) => $"The container is managed by {state[RecreateState.ManagedPrefix.Length..]}; update it there.",
        _ => "The container cannot be recreated safely.",
    };

    private static string? ManagedBy(JsonObject container)
    {
        var labels = container["Config"]?["Labels"] as JsonObject;
        foreach (var (prefix, tool) in ManagedByLabel)
        {
            if (labels?.Any(l => l.Key.StartsWith(prefix, StringComparison.Ordinal)) == true)
            {
                return tool;
            }
        }

        return ManagedByName.FirstOrDefault(m => Name(container).StartsWith(m.NamePrefix, StringComparison.Ordinal)).Tool;
    }

    private static bool IsCompose(JsonObject container) =>
        container["Config"]?["Labels"] is JsonObject labels && Str(labels["com.docker.compose.project"]).Length > 0 && Str(labels["com.docker.compose.service"]).Length > 0;

    /// <summary>Container, mit denen sich dieser Netzwerk, IPC oder Prozesse teilt ("container:…").</summary>
    private static IEnumerable<string> SharedWith(JsonObject container) =>
        new[] { "NetworkMode", "IpcMode", "PidMode" }
            .Select(key => Str(container["HostConfig"]?[key]))
            .Where(mode => mode.StartsWith("container:", StringComparison.Ordinal))
            .Select(mode => mode["container:".Length..]);

    private static bool DependsOn(JsonObject other, string name, string id) =>
        SharedWith(other).Any(target => IsReference(target, name, id))
        // Alte Links ("--link"): "/db:/web/db" zeigt auf den Container, nicht auf seinen Namen
        || other["HostConfig"]?["Links"] is JsonArray links && links.Any(l => Str(l).Split(':')[0].TrimStart('/') == name);

    private static bool IsReference(string target, JsonObject container) => IsReference(target, Name(container), Str(container["Id"]));

    private static bool IsReference(string target, string name, string id) =>
        target.Length > 0 && (target.TrimStart('/') == name || target.Length >= 12 && id.StartsWith(target, StringComparison.Ordinal));

    /// <summary>"91a5024e053f" bzw. "sha256:91a5…" zu "sha256:91a5024e053f…".</summary>
    private static bool IsIdOf(string image, string imageId)
    {
        var hex = image.StartsWith("sha256:", StringComparison.Ordinal) ? image["sha256:".Length..] : image;
        return hex.Length >= 12 && hex.All(char.IsAsciiHexDigitLower) && imageId.Replace("sha256:", "", StringComparison.Ordinal).StartsWith(hex, StringComparison.Ordinal);
    }

    /// <summary>"ghcr.io/org/app:1.2" → "ghcr.io/org/app".</summary>
    private static string Repository(string image)
    {
        var name = image.Split('@')[0];
        var colon = name.LastIndexOf(':');
        return colon > name.LastIndexOf('/') ? name[..colon] : name;
    }

    // --- Konfiguration übernehmen --------------------------------------------------------------------

    /// <param name="Body">Auftrag für "containers/create".</param>
    /// <param name="Networks">Weitere Netzwerke, die nach dem Anlegen verbunden werden (ältere Docker nehmen beim Anlegen nur eines).</param>
    public sealed record Blueprint(JsonObject Body, IReadOnlyList<(string Network, JsonObject Endpoint)> Networks);

    /// <summary>
    /// Auftrag zum Neuanlegen aus "inspect". HostConfig geht unverändert mit (auch Felder, die dieser Agent nicht kennt); aus
    /// Config fällt weg, was nur vom alten Image geerbt ist, denn beim Anlegen ergänzt Docker es aus dem neuen.
    /// </summary>
    /// <param name="image">"inspect" des Images, auf dem der alte Container läuft.</param>
    /// <exception cref="NotSupportedException">Netzwerke lassen sich nicht eindeutig zuordnen.</exception>
    public static Blueprint CreateBlueprint(JsonObject container, JsonObject image, string hostName, Version apiVersion)
    {
        var id = Str(container["Id"]);
        var shortId = id.Length >= 12 ? id[..12] : id;
        var config = (container["Config"] as JsonObject)?.DeepClone().AsObject() ?? throw new NotSupportedException("Docker returned no configuration for the container.");
        var host = (container["HostConfig"] as JsonObject)?.DeepClone().AsObject() ?? [];
        var inherited = image["Config"] as JsonObject ?? [];
        var mode = Str(host["NetworkMode"]);

        RemoveInherited(config, inherited);
        KeepVolumes(config, host, container, inherited);

        // Ohne Angabe heißt ein Container wie seine ID; mit Netzwerk des Hosts bzw. eines anderen Containers wie dieser
        var name = Str(config["Hostname"]);
        if (name == shortId || mode.StartsWith("container:", StringComparison.Ordinal) || Str(host["UTSMode"]) == "host"
            || mode == "host" && (name == hostName || $"{name}.{Str(config["Domainname"])}" == hostName || name == hostName.Split('.')[0]))
        {
            config.Remove("Hostname");
            config.Remove("Domainname");
        }

        DropImageOnlyPorts(config, host, inherited, sharedNetwork: mode.StartsWith("container:", StringComparison.Ordinal));

        // inspect meldet "/db:/web/db", beim Anlegen heißt es "db:db"
        if (host["Links"] is JsonArray { Count: > 0 } links)
        {
            host["Links"] = new JsonArray(links.Select(l => Str(l)).Where(l => l.Contains(':'))
                .Select(l => (JsonNode?)JsonValue.Create($"{l.Split(':')[0].TrimStart('/')}:{l.Split('/')[^1]}")).ToArray());
        }

        host.Remove("ContainerIDFile");

        var (main, extra) = Networks(container, host, config, shortId, apiVersion);
        var body = config;
        body["HostConfig"] = host;
        if (main is { } endpoint)
        {
            body["NetworkingConfig"] = new JsonObject { ["EndpointsConfig"] = new JsonObject { [endpoint.Network] = endpoint.Endpoint } };
        }

        return new Blueprint(body, extra);
    }

    /// <summary>Werte entfernen, die unverändert aus dem alten Image stammen (nach denselben Regeln, nach denen Docker sie ergänzt).</summary>
    private static void RemoveInherited(JsonObject config, JsonObject image)
    {
        foreach (var key in new[] { "User", "WorkingDir", "StopSignal", "Shell" })
        {
            if (config.ContainsKey(key) && JsonNode.DeepEquals(config[key], image[key]))
            {
                config.Remove(key);
            }
        }

        if (config["Env"] is JsonArray env)
        {
            var fromImage = (image["Env"] as JsonArray ?? []).Select(Str).ToHashSet(StringComparer.Ordinal);
            config["Env"] = new JsonArray(env.Select(Str).Where(e => !fromImage.Contains(e)).Select(e => (JsonNode?)JsonValue.Create(e)).ToArray());
        }

        if (config["Labels"] is JsonObject labels && image["Labels"] is JsonObject imageLabels)
        {
            foreach (var key in labels.Where(l => imageLabels.ContainsKey(l.Key) && Str(l.Value) == Str(imageLabels[l.Key])).Select(l => l.Key).ToList())
            {
                labels.Remove(key);
            }
        }

        // Entrypoint und Cmd gehören zusammen: Docker ergänzt Cmd aus dem Image nur, wenn kein eigener Entrypoint gesetzt ist
        var sameEntrypoint = SameList(config["Entrypoint"], image["Entrypoint"]);
        var sameCmd = SameList(config["Cmd"], image["Cmd"]);
        if (sameEntrypoint && (sameCmd || !IsEmpty(config["Cmd"])))
        {
            config.Remove("Entrypoint");
            if (sameCmd)
            {
                config.Remove("Cmd");
            }
        }
        else if (IsEmpty(config["Entrypoint"]) && !IsEmpty(image["Entrypoint"]))
        {
            config["Entrypoint"] = new JsonArray(JsonValue.Create("")); // --entrypoint "": ausdrücklich keiner
        }

        // Healthcheck: einzelne Werte, damit ein eigenes Intervall nicht auch den Testbefehl des alten Images festhält
        if (config["Healthcheck"] is JsonObject health && image["Healthcheck"] is JsonObject imageHealth)
        {
            foreach (var key in health.Where(h => JsonNode.DeepEquals(h.Value, imageHealth[h.Key])).Select(h => h.Key).ToList())
            {
                health.Remove(key);
            }

            if (health.Count == 0)
            {
                config.Remove("Healthcheck");
            }
        }

        config.Remove("OnBuild");
    }

    /// <summary>
    /// Anonyme Volumes (VOLUME im Image, "-v /pfad") mitnehmen: Sie stehen nur unter "Mounts" und bekämen sonst ein neues,
    /// leeres Volume. Benannte und Ordner des Hosts stehen schon in HostConfig.
    /// </summary>
    private static void KeepVolumes(JsonObject config, JsonObject host, JsonObject container, JsonObject image)
    {
        var bound = (host["Binds"] as JsonArray ?? []).Select(Str).Select(b => b.Split(':')).Where(b => b.Length > 1).Select(b => Path(b[1])).ToHashSet(StringComparer.Ordinal);
        var declared = config["Volumes"] as JsonObject;
        foreach (var mount in (container["Mounts"] as JsonArray ?? []).OfType<JsonObject>().Where(m => Str(m["Type"]) == "volume" && Str(m["Name"]).Length > 0))
        {
            var target = Path(Str(mount["Destination"]));
            declared?.Remove(Str(mount["Destination"]));
            if (bound.Contains(target))
            {
                continue;
            }

            if ((host["Mounts"] as JsonArray)?.OfType<JsonObject>().FirstOrDefault(m => Path(Str(m["Target"])) == target) is { } known)
            {
                if (Str(known["Source"]).Length == 0)
                {
                    known["Source"] = Str(mount["Name"]); // --mount type=volume ohne Namen
                }

                continue;
            }

            if (host["Mounts"] is not JsonArray mounts)
            {
                host["Mounts"] = mounts = [];
            }

            var volume = new JsonObject { ["Type"] = "volume", ["Source"] = Str(mount["Name"]), ["Target"] = target };
            if (mount["RW"] is JsonValue rw && !Bool(rw))
            {
                volume["ReadOnly"] = true;
            }

            mounts.Add((JsonNode)volume);
        }

        foreach (var (path, _) in image["Volumes"] as JsonObject ?? [])
        {
            declared?.Remove(path);
        }

        static string Path(string path) => path.Length > 1 ? path.TrimEnd('/') : path;
    }

    private static void DropImageOnlyPorts(JsonObject config, JsonObject host, JsonObject image, bool sharedNetwork)
    {
        if (config["ExposedPorts"] is not JsonObject exposed)
        {
            return;
        }

        var published = host["PortBindings"] as JsonObject;
        foreach (var port in exposed.Select(p => p.Key).Where(p => sharedNetwork || image["ExposedPorts"]?[p] is not null && published?.ContainsKey(p) != true).ToList())
        {
            exposed.Remove(port);
        }

        if (exposed.Count == 0)
        {
            config.Remove("ExposedPorts");
        }
    }

    /// <summary>Netzwerk, mit dem der Container angelegt wird, und die übrigen; nur Einstellungen, keine vergebenen Adressen.</summary>
    private static ((string Network, JsonObject Endpoint)? Main, List<(string Network, JsonObject Endpoint)> Extra) Networks(
        JsonObject container, JsonObject host, JsonObject config, string shortId, Version apiVersion)
    {
        var mode = Str(host["NetworkMode"]);
        if (mode is "host" or "none" || mode.StartsWith("container:", StringComparison.Ordinal) || Bool(config["NetworkDisabled"]))
        {
            return (null, []);
        }

        var networks = (container["NetworkSettings"]?["Networks"] as JsonObject ?? []).Where(n => n.Value is JsonObject).ToDictionary(n => n.Key, n => n.Value!.AsObject());
        if (networks.Count == 0)
        {
            throw new NotSupportedException("The container is not connected to any network although it was started with one.");
        }

        var isDefault = mode is "" or "default" or "bridge";
        var wanted = isDefault ? "bridge" : mode;
        // Als Netzwerk-ID angegeben, oder seit dem Start vom ursprünglichen Netzwerk getrennt: dann das erste verbundene
        var main = networks.ContainsKey(wanted) ? wanted
            : networks.FirstOrDefault(n => Str(n.Value["NetworkID"]) is { Length: > 0 } nid && wanted.Length >= 12 && nid.StartsWith(wanted, StringComparison.Ordinal)).Key
              ?? networks.Keys.First();

        var endpoint = Endpoint(networks[main], shortId, main == "bridge", Str(config["MacAddress"]).Length > 0, apiVersion);
        if (!isDefault || main != "bridge" || endpoint.Count > 0)
        {
            host["NetworkMode"] = main;
        }

        var extra = networks.Where(n => n.Key != main).Select(n => (n.Key, Endpoint(n.Value, shortId, n.Key == "bridge", false, apiVersion))).ToList();
        return (main == "bridge" && endpoint.Count == 0 ? null : (main, endpoint), extra);
    }

    private static JsonObject Endpoint(JsonObject network, string shortId, bool isBridge, bool ownMac, Version apiVersion)
    {
        var endpoint = new JsonObject();
        foreach (var key in new[] { "IPAMConfig", "DriverOpts" })
        {
            if (network[key] is JsonObject { Count: > 0 } value)
            {
                endpoint[key] = value.DeepClone();
            }
        }

        if (network["Links"] is JsonArray { Count: > 0 } links)
        {
            endpoint["Links"] = links.DeepClone();
        }

        // Docker trägt die kurze ID des Containers selbst als Alias ein; das Standardnetz kennt keine Aliase
        var aliases = (network["Aliases"] as JsonArray ?? []).Select(Str).Where(a => a.Length > 0 && a != shortId).Distinct().ToList();
        if (aliases.Count > 0 && !isBridge)
        {
            endpoint["Aliases"] = new JsonArray(aliases.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray());
        }

        if (network["GwPriority"] is JsonValue priority && priority.TryGetValue<int>(out var p) && p != 0)
        {
            endpoint["GwPriority"] = p;
        }

        // Feste MAC-Adresse. Von Docker vergebene ("02:42:…", aus der IP abgeleitet) nie übernehmen: Bekommt später ein anderer
        // Container diese IP, gäbe es die Adresse doppelt im Netz.
        var mac = Str(network["MacAddress"]);
        if (!ownMac && mac.Length > 0 && !mac.StartsWith("02:42:", StringComparison.OrdinalIgnoreCase) && apiVersion >= new Version(1, 44))
        {
            endpoint["MacAddress"] = mac;
        }

        return endpoint;
    }

    // --- Ablauf --------------------------------------------------------------------------------------

    /// <summary>Was der Ablauf von außen braucht (in Tests ersetzt).</summary>
    /// <param name="Pull">"docker pull" (nimmt die Anmeldungen der docker-CLI); Plattform nur, wenn sie von der des Hosts abweicht.</param>
    /// <param name="ShowLogs">Letzte Zeilen des Containers ins Job-Log.</param>
    public sealed record Tools(Func<string, string?, CancellationToken, Task<bool>> Pull, Func<string, Task> ShowLogs, Func<TimeSpan, CancellationToken, Task> Delay, string HostName);

    public static async Task<DockerUpdater.TargetResult> UpdateAsync(IDockerEngine engine, string name, Tools tools, Action<string> log, CancellationToken ct)
    {
        try
        {
            return await UpdateCoreAsync(engine, name, tools, log, ct);
        }
        catch (Exception e) when (e is DockerEngineException or NotSupportedException)
        {
            return Fail(name, $"{name}: {e.Message} The container was not changed.", log);
        }
    }

    private static async Task<DockerUpdater.TargetResult> UpdateCoreAsync(IDockerEngine engine, string name, Tools tools, Action<string> log, CancellationToken ct)
    {
        var all = await ContainersAsync(engine, ct);
        if (all.FirstOrDefault(c => Name(c) == name) is not { } container)
        {
            return Fail(name, $"Container {name} not found.", log);
        }

        if (Blocker(container, all, tools.HostName) is { } blocker)
        {
            return Skip(name, $"{name}: {Reason(blocker)}", log);
        }

        if (all.Any(c => Name(c) == name + OldSuffix))
        {
            return Skip(name, $"{name}: {name + OldSuffix} from an interrupted update still exists. If {name} works, remove it and try again.", log);
        }

        var image = Str(container["Config"]?["Image"]);
        var imageId = Str(container["Image"]);
        var running = DockerUpdater.WasRunning(Str(container["State"]?["Status"]));
        log($"[agent] {name}: started without Compose, image {image}{(running ? "" : " (stopped, stays stopped)")}");
        if (await engine.GetAsync($"images/{imageId}/json", ct) is not JsonObject oldImage)
        {
            return Fail(name, $"{name}: the image it was created from is gone, so it is unknown which settings are its own. The container was not changed.", log);
        }

        if (oldImage["RepoDigests"] is not JsonArray { Count: > 0 })
        {
            return Skip(name, $"{name}: {image} was built on this host and is in no registry. Build it again and recreate the container.", log);
        }

        foreach (var network in (container["NetworkSettings"]?["Networks"] as JsonObject ?? []).Select(n => n.Key))
        {
            if (await engine.GetAsync($"networks/{Uri.EscapeDataString(network)}", ct) is null)
            {
                return Fail(name, $"{name}: its network {network} no longer exists. The container was not changed.", log);
            }
        }

        // Anderes System als der Host (--platform): sonst zöge Docker das Image für den Host
        var platform = Platform(oldImage, engine.Architecture);
        if (!await tools.Pull(image, platform, ct))
        {
            return Fail(name, $"Pulling the image for {name} failed (see log). The container was not changed.", log);
        }

        if (await engine.GetAsync($"images/{image}/json", ct) is not JsonObject newImage)
        {
            return Fail(name, $"{name}: {image} is not there after pulling it. The container was not changed.", log);
        }

        if (Str(newImage["Id"]) == imageId)
        {
            var current = $"{name}: image was already current{(running ? ", container is running" : " (left stopped)")}.";
            log($"[agent] {current}");
            return new DockerUpdater.TargetResult(name, false, current);
        }

        // Das Ziehen kann dauern: mit dem Stand von jetzt weiterarbeiten
        if (await engine.GetAsync($"containers/{name}/json", ct) is not JsonObject now || Str(now["Id"]) != Str(container["Id"]))
        {
            return Fail(name, $"{name} was replaced by someone else in the meantime. Nothing was changed.", log);
        }

        return await ReplaceAsync(engine, name, now, CreateBlueprint(now, oldImage, tools.HostName, engine.ApiVersion), platform, image, tools, log, ct);
    }

    private static async Task<DockerUpdater.TargetResult> ReplaceAsync(IDockerEngine engine, string name, JsonObject old, Blueprint blueprint, string? platform, string image,
        Tools tools, Action<string> log, CancellationToken ct)
    {
        var oldId = Str(old["Id"]);
        var status = Str(old["State"]?["Status"]);
        var running = DockerUpdater.WasRunning(status);
        string? newId = null;
        var (stopped, renamed) = (false, false);
        try
        {
            // Zuerst den neuen vollständig anlegen: Lehnt Docker die Konfiguration ab, läuft der alte noch
            if (await engine.GetAsync($"containers/{name + NewSuffix}/json", ct) is JsonObject stale)
            {
                log($"[agent] Removing {name + NewSuffix}, left by an interrupted update (it was never started).");
                await engine.DeleteAsync($"containers/{Str(stale["Id"])}?v=false&force=true", ct);
            }

            log($"[agent] {name}: creating the new container with the same settings");
            var created = await engine.PostAsync(
                $"containers/create?name={Uri.EscapeDataString(name + NewSuffix)}{(platform is null ? "" : $"&platform={Uri.EscapeDataString(platform)}")}", blueprint.Body, CallTimeout, ct);
            newId = Str(created?["Id"]);
            if (newId.Length == 0)
            {
                newId = null;
                throw new DockerEngineException("Docker returned no ID for the new container.");
            }

            foreach (var (network, endpoint) in blueprint.Networks)
            {
                await engine.PostAsync($"networks/{Uri.EscapeDataString(network)}/connect", new JsonObject { ["Container"] = newId, ["EndpointConfig"] = endpoint.DeepClone() }, CallTimeout, ct);
            }

            if (running)
            {
                log($"[agent] {name}: stopping the old container (kept until the new one runs)");
                if (status == "paused")
                {
                    await engine.PostAsync($"containers/{oldId}/unpause", null, CallTimeout, ct);
                }

                stopped = true;
                await engine.PostAsync($"containers/{oldId}/stop", null, StopTimeout(old), ct);
            }

            renamed = true;
            await engine.PostAsync($"containers/{oldId}/rename?name={Uri.EscapeDataString(name + OldSuffix)}", null, CallTimeout, ct);
            await engine.PostAsync($"containers/{newId}/rename?name={Uri.EscapeDataString(name)}", null, CallTimeout, ct);

            var note = " (left stopped)";
            if (running)
            {
                await engine.PostAsync($"containers/{newId}/start", null, CallTimeout, ct);
                note = await WaitAsync(engine, newId, tools, ct) ? "" : " (health check still starting)";
            }

            await RemoveOldAsync(engine, oldId, name, log);
            var summary = $"{name} updated to the current image of {image}{(running ? " and running" : "")}{note}.";
            log($"[agent] {summary}");
            return new DockerUpdater.TargetResult(name, true, summary);
        }
        catch (Exception e)
        {
            if (newId is not null && renamed)
            {
                await TryAsync(() => tools.ShowLogs(newId));
            }

            var cause = e is OperationCanceledException ? "the job was cancelled" : e.Message.TrimEnd('.');
            log($"[agent] {name}: {cause}. Going back to the old container.");
            var problem = await RollBackAsync(engine, name, oldId, newId, stopped, renamed);
            if (ct.IsCancellationRequested)
            {
                log($"[agent] {problem ?? $"{name}: the old container is back."}");
                throw;
            }

            return Fail(name, problem is null
                ? $"{name} was not updated: {cause}. The old container is back{(running ? " and running" : "")}."
                : $"{name} was not updated: {cause}. {problem}", log);
        }
    }

    /// <summary>
    /// Alten Zustand wiederherstellen, auch wenn der Auftrag abgebrochen wurde. Jeder Schritt wird versucht, auch wenn einer
    /// davor scheitert; der Text sagt dann, was von Hand zu tun ist. null = alles wieder wie vorher.
    /// </summary>
    private static async Task<string?> RollBackAsync(IDockerEngine engine, string name, string oldId, string? newId, bool stopped, bool renamed)
    {
        string? problem = null;
        if (newId is not null && await TryAsync(() => engine.DeleteAsync($"containers/{newId}?v=false&force=true", CancellationToken.None)) is { } e1)
        {
            problem = $"The new container could not be removed ({e1}).";
        }

        // Ob das Umbenennen noch geklappt hat, sagt nur Docker selbst
        if (renamed)
        {
            var current = "";
            await TryAsync(async () => current = Name(await engine.GetAsync($"containers/{oldId}/json", CancellationToken.None) as JsonObject ?? []));
            if (current != name
                && await TryAsync(() => engine.PostAsync($"containers/{oldId}/rename?name={Uri.EscapeDataString(name)}", null, CallTimeout, CancellationToken.None)) is { } e2)
            {
                problem = $"The old container is still named {name + OldSuffix} ({e2}). On the host: docker rename {name + OldSuffix} {name}";
            }
        }

        if (stopped && await TryAsync(() => engine.PostAsync($"containers/{oldId}/start", null, CallTimeout, CancellationToken.None)) is { } e3)
        {
            problem = $"{problem} The old container could not be started again ({e3}).".Trim();
        }

        return problem;
    }

    private static async Task RemoveOldAsync(IDockerEngine engine, string oldId, string name, Action<string> log)
    {
        // ohne "v": Volumes bleiben immer. Nicht abbrechbar: der neue läuft schon
        if (await TryAsync(() => engine.DeleteAsync($"containers/{oldId}?v=false&force=false", CancellationToken.None)) is { } error)
        {
            log($"[agent] {name}: the new container works, but the old one ({name + OldSuffix}) could not be removed: {error}");
        }
    }

    /// <summary>
    /// Warten, bis der neue Container eine Weile ohne Neustart läuft und sein Healthcheck zufrieden ist. false = der Healthcheck
    /// hat sich in der Zeit noch nicht entschieden; alles andere ist ein Fehler (und damit ein Rückfall).
    /// </summary>
    private static async Task<bool> WaitAsync(IDockerEngine engine, string id, Tools tools, CancellationToken ct)
    {
        var (waited, stable, restarts) = (TimeSpan.Zero, TimeSpan.Zero, 0);
        while (true)
        {
            await tools.Delay(Poll, ct);
            waited += Poll;
            var container = await engine.GetAsync($"containers/{id}/json", ct) as JsonObject ?? throw new DockerEngineException("the new container disappeared");
            var status = Str(container["State"]?["Status"]);
            var health = Str(container["State"]?["Health"]?["Status"]);
            var count = container["RestartCount"] is JsonValue c && c.TryGetValue<int>(out var n) ? n : 0;
            if (status is "exited" or "dead")
            {
                throw new DockerEngineException($"the new container stopped right away (exit code {container["State"]?["ExitCode"]})");
            }

            if (health == "unhealthy")
            {
                throw new DockerEngineException("the new container is unhealthy");
            }

            stable = status == "running" && count == restarts ? stable + Poll : TimeSpan.Zero;
            restarts = count;
            var settled = stable >= Settle;
            if (settled && health != "starting")
            {
                return true;
            }

            if (waited >= HealthWait(container))
            {
                return settled ? false : throw new DockerEngineException($"the new container does not stay up (state {status}, {count} restarts)");
            }
        }
    }

    /// <summary>So lange darf der Healthcheck brauchen: Anlaufzeit plus alle Versuche, zwischen einer und fünf Minuten.</summary>
    public static TimeSpan HealthWait(JsonObject container)
    {
        if (container["State"]?["Health"] is null || container["Config"]?["Healthcheck"] is not JsonObject check)
        {
            return MinWait;
        }

        var retries = check["Retries"] is JsonValue r && r.TryGetValue<int>(out var n) && n > 0 ? n : 3;
        var total = Duration("StartPeriod", 0) + retries * (Duration("Interval", 30) + Duration("Timeout", 30));
        return TimeSpan.FromSeconds(Math.Clamp(total, MinWait.TotalSeconds, MaxWait.TotalSeconds));

        // Docker gibt Nanosekunden an, 0 = Standard
        double Duration(string key, double standard) => check[key] is JsonValue v && v.TryGetValue<long>(out var ns) && ns > 0 ? ns / 1e9 : standard;
    }

    private static TimeSpan StopTimeout(JsonObject container)
    {
        var seconds = container["Config"]?["StopTimeout"] is JsonValue v && v.TryGetValue<int>(out var s) ? s : 10;
        return TimeSpan.FromSeconds(Math.Clamp(seconds, 10, 3600) + 60);
    }

    /// <summary>"linux/arm/v7", wenn das Image nicht für die Architektur des Hosts ist; sonst null.</summary>
    private static string? Platform(JsonObject image, string? hostArchitecture)
    {
        var architecture = Str(image["Architecture"]);
        if (architecture.Length == 0 || hostArchitecture is null || architecture == hostArchitecture)
        {
            return null;
        }

        var variant = Str(image["Variant"]);
        return $"{(Str(image["Os"]) is { Length: > 0 } os ? os : "linux")}/{architecture}{(variant.Length > 0 ? $"/{variant}" : "")}";
    }

    private static async Task<List<JsonObject>> ContainersAsync(IDockerEngine engine, CancellationToken ct)
    {
        var result = new List<JsonObject>();
        foreach (var id in (await engine.GetAsync("containers/json?all=true", ct) as JsonArray ?? []).Select(c => Str(c?["Id"])).Where(id => id.Length > 0))
        {
            if (await engine.GetAsync($"containers/{id}/json", ct) is JsonObject container)
            {
                result.Add(container);
            }
        }

        return result;
    }

    private static async Task<string?> TryAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception e)
        {
            return e.Message.TrimEnd('.');
        }
    }

    private static DockerUpdater.TargetResult Fail(string name, string error, Action<string> log)
    {
        log($"[agent] {error}");
        return new DockerUpdater.TargetResult(name, false, "", error);
    }

    private static DockerUpdater.TargetResult Skip(string name, string reason, Action<string> log)
    {
        log($"[agent] {reason}");
        return new DockerUpdater.TargetResult(name, false, "", SkipReason: reason);
    }

    // --- JSON-Helfer ---------------------------------------------------------------------------------

    private static string Name(JsonObject container) => Str(container["Name"]).TrimStart('/');

    private static string Str(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var s) ? s : "";

    private static bool Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) && b;

    private static bool IsEmpty(JsonNode? list) => list is not JsonArray { Count: > 0 };

    /// <summary>Gleiche Liste; fehlend, null und leer sind dasselbe.</summary>
    private static bool SameList(JsonNode? a, JsonNode? b) => IsEmpty(a) ? IsEmpty(b) : JsonNode.DeepEquals(a, b);
}
