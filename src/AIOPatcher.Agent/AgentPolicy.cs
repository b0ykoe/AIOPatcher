using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AIOPatcher.Agent;

[JsonConverter(typeof(JsonStringEnumConverter<PatchPermission>))]
public enum PatchPermission
{
    None,
    Security,
    All,
}

/// <summary>
/// Lokale Policy auf dem Host (policy.json im Agent-Verzeichnis). Der Server kann sie nicht ändern:
/// Selbst ein kompromittierter Server kann nicht mehr anstoßen, als hier erlaubt ist.
/// </summary>
/// <param name="AllowSelfUpdate">Signierte Agent-Updates vom Server automatisch installieren.</param>
/// <param name="AllowAppUpdates">Programm-Updates per winget erlauben (zusätzlich muss der Server sie freigeben).</param>
/// <param name="TrustServerUpdates">
/// Updates annehmen, die der AIOPatcher-Server selbst signiert hat (Image ohne Release-Schlüssel). false = nur noch per
/// Installationsbefehl aktualisieren. Agents mit eingebautem Release-Schlüssel ignorieren Server-Signaturen ohnehin.
/// </param>
/// <param name="DisabledModules">Module, die auf diesem Host nie laufen (z. B. "users", "firewall"); Aufträge dafür lehnt der Agent ab.</param>
/// <param name="AllowSystemChanges">
/// Firewall, SSH/RDP-Einstellungen und lokale Benutzer ändern lassen sowie beim Patchen alte Kernel entfernen. Ab Werk
/// aus: Diese Aktionen können einen Host aussperren, übernehmen oder nicht mehr starten lassen, daher muss sie jeder
/// Host selbst freigeben (zusätzlich zu den Schaltern im Dashboard).
/// </param>
/// <param name="AllowSourceFixes">
/// Dauerhaft kaputte Fremd-Paketquellen (404, Repo eingestellt) vor dem Patchen nach /etc/apt/aiopatcher-disabled
/// verschieben (zusätzlich muss der Schalter im Dashboard an sein). Distributions-Quellen fasst der Agent nie an.
/// </param>
/// <param name="AllowAutoUpdateChanges">
/// Die eigene Update-Automatik (unattended-upgrades, Windows Update) auf Wunsch aus dem Dashboard an- oder abschalten.
/// </param>
/// <param name="AllowMonitoringChanges">
/// Monitoring-Clients (Wazuh, Checkmk) installieren, umstellen und deinstallieren lassen. Ab Werk aus: Ein falsches Ziel
/// leitet Logs und Messwerte an einen fremden Server, daher muss das jeder Host selbst freigeben. Lesen geht immer.
/// </param>
/// <param name="AllowServerUpdate">
/// Auf dem Host, auf dem der AIOPatcher-Server läuft: "Jetzt aktualisieren" im Dashboard darf aiopatcher-update starten.
/// Ab Werk aus.
/// </param>
/// <param name="AllowUpdateRecipes">
/// Update-Rezepte ausführen: das App-eigene Update-Skript (z. B. mailcow update.sh) statt pull/up. Nur mitgelieferte
/// Rezepte; zusätzlich gelten allowAppUpdates und allowPatch All. Ab Werk aus, weil solche Skripte mehr ändern als ein Image
/// (Git, Konfiguration, ganzer Stack).
/// </param>
/// <param name="AllowContainerManagement">
/// Mini-Docker-Manager: Container starten, stoppen, neu starten, löschen und Platz freigeben (docker.manage). Ab Werk aus;
/// nur hier auf dem Host einschaltbar, nie vom Server oder über den Installationsbefehl.
/// </param>
/// <param name="AllowComposeEdit">
/// Zusätzlich Compose-Dateien lesen, bearbeiten und neue Stacks anlegen. Wer das darf, ist root auf dem Host (privileged,
/// Bind-Mount von /). Ab Werk aus; nur Dateien unter <paramref name="ComposeRoot"/>.
/// </param>
/// <param name="ComposeRoot">Basisordner für bearbeitbare Compose-Dateien und neue Stacks; null = <see cref="DefaultComposeRoot"/>.</param>
/// <param name="AllowUpdateFixes">
/// Windows: einzelne Update-Pakete (.msu/.cab) installieren, die der Server vorhält, und den Komponentenspeicher
/// reparieren (DISM /RestoreHealth, sfc /scannow) – für Updates, die immer wieder scheitern. Ab Werk aus: Ein Paket
/// installiert Systemdateien, daher muss das jeder Host selbst freigeben. Die Datei muss per SHA-256 passen.
/// </param>
/// <param name="AllowReleaseUpgrade">
/// Das Distributions-Upgrade auf das nächste Release ausführen lassen (Debian: Quellen umschreiben und full-upgrade,
/// Ubuntu: do-release-upgrade). Ab Werk aus, und das aus gutem Grund: Von allen Aktionen ist das die einzige, nach der
/// ein Host gar nicht mehr hochkommen kann. Der Agent prüft vor dem Start noch einmal selbst, ob es gefahrlos geht,
/// und lehnt ab, sobald ein Blocker übrig ist.
/// </param>
public sealed record AgentPolicy(PatchPermission AllowPatch = PatchPermission.All, bool AllowReboot = true, bool AllowSelfUpdate = true, bool AllowAppUpdates = true, bool TrustServerUpdates = true,
    bool AllowSystemChanges = false, IReadOnlyList<string>? DisabledModules = null, bool AllowSourceFixes = true,
    bool AllowAutoUpdateChanges = true, bool AllowMonitoringChanges = false, bool AllowServerUpdate = false, bool AllowUpdateRecipes = false,
    bool AllowContainerManagement = false, bool AllowComposeEdit = false, string? ComposeRoot = null, bool AllowUpdateFixes = false,
    bool AllowReleaseUpgrade = false)
{
    /// <summary>Für die Anzeige im Dashboard (Systemdaten): alle Werte der policy.json.</summary>
    public AIOPatcher.Contracts.AgentPolicyReport ToReport() => new(AllowPatch.ToString(), AllowReboot, AllowSelfUpdate, AllowAppUpdates, TrustServerUpdates,
        AllowSystemChanges, AllowSourceFixes, AllowAutoUpdateChanges, AllowMonitoringChanges, AllowServerUpdate, AllowUpdateRecipes,
        AllowContainerManagement, AllowComposeEdit, EffectiveComposeRoot, DisabledModules ?? [], AllowUpdateFixes, AllowReleaseUpgrade);

    public const string DefaultComposeRoot = "/opt/stacks";

    /// <summary>Basisordner für Compose-Dateien (normalisiert, ohne "/" am Ende).</summary>
    public string EffectiveComposeRoot => string.IsNullOrWhiteSpace(ComposeRoot) ? DefaultComposeRoot : ComposeRoot;

    /// <summary>"composeRoot": absoluter Ordner, nicht "/" (sonst wäre jede Datei des Systems bearbeitbar).</summary>
    public static string NormalizeComposeRoot(string value)
    {
        if (!value.StartsWith('/') || value.Contains('\0'))
        {
            throw new ArgumentException("composeRoot: an absolute path such as /opt/stacks.");
        }

        var full = Platforms.Docker.DockerManager.Normalize(value).TrimEnd('/');
        return full.Length == 0 ? throw new ArgumentException("composeRoot must not be \"/\".") : full;
    }

    /// <summary>Modul auf diesem Host gesperrt? (system und agent lassen sich nicht sperren.)</summary>
    public bool IsModuleDisabled(string module) =>
        !AIOPatcher.Contracts.AgentModules.Required.Contains(module) && (DisabledModules ?? []).Contains(module, StringComparer.OrdinalIgnoreCase);

    /// <summary>Einzelnen Schalter in policy.json setzen (Befehl "policy set"), übrige Einträge bleiben.</summary>
    public static AgentPolicy Set(string directory, string key, string value)
    {
        var policy = Load(directory);
        bool Bool() => bool.TryParse(value, out var b) ? b : throw new ArgumentException($"'{value}' is not true/false.");
        policy = key.ToLowerInvariant() switch
        {
            "allowpatch" => policy with { AllowPatch = Enum.TryParse<PatchPermission>(value, true, out var p) ? p : throw new ArgumentException("allowPatch: None, Security or All.") },
            "allowreboot" => policy with { AllowReboot = Bool() },
            "allowselfupdate" => policy with { AllowSelfUpdate = Bool() },
            "allowappupdates" => policy with { AllowAppUpdates = Bool() },
            "trustserverupdates" => policy with { TrustServerUpdates = Bool() },
            "allowsystemchanges" => policy with { AllowSystemChanges = Bool() },
            "allowsourcefixes" => policy with { AllowSourceFixes = Bool() },
            "allowautoupdatechanges" => policy with { AllowAutoUpdateChanges = Bool() },
            "allowmonitoringchanges" => policy with { AllowMonitoringChanges = Bool() },
            "allowserverupdate" => policy with { AllowServerUpdate = Bool() },
            "allowupdaterecipes" => policy with { AllowUpdateRecipes = Bool() },
            "allowcontainermanagement" => policy with { AllowContainerManagement = Bool() },
            "allowcomposeedit" => policy with { AllowComposeEdit = Bool() },
            "allowupdatefixes" => policy with { AllowUpdateFixes = Bool() },
            "allowreleaseupgrade" => policy with { AllowReleaseUpgrade = Bool() },
            "composeroot" => policy with { ComposeRoot = NormalizeComposeRoot(value) },
            "disabledmodules" => policy with { DisabledModules = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is var list && list.All(m => AIOPatcher.Contracts.AgentModules.All.Contains(m)) ? list : throw new ArgumentException($"disabledModules: comma-separated list of {string.Join(", ", AIOPatcher.Contracts.AgentModules.All)}.") },
            _ => throw new ArgumentException($"Unknown policy key '{key}'."),
        };
        File.WriteAllText(Path.Combine(directory, FileName), JsonSerializer.Serialize(policy, AgentPolicyJsonContext.Default.AgentPolicy) + "\n");
        return policy;
    }

    public const string FileName = "policy.json";

    public static AgentPolicy Load(string directory)
    {
        var path = Path.Combine(directory, FileName);
        if (!File.Exists(path))
        {
            return new AgentPolicy();
        }

        return JsonSerializer.Deserialize(File.ReadAllText(path), AgentPolicyJsonContext.Default.AgentPolicy)
               ?? throw new InvalidDataException($"{FileName} is empty.");
    }

    /// <summary>
    /// policy.json vervollständigen: Schalter, die in der Datei fehlen (etwa weil ein Update sie neu mitbringt), mit ihrem
    /// Standardwert eintragen. So zeigt die Datei immer alle Einstellungen dieser Version, und niemand muss die Namen
    /// neuer Schalter kennen, um sie zu finden. Vorhandene Werte und unbekannte Einträge bleiben unverändert; fehlt die
    /// Datei, entsteht sie mit allen Standardwerten. Geschrieben wird nur, wenn etwas fehlt (Kommentare gehen dann verloren).
    /// </summary>
    /// <returns>Die ergänzten Schlüssel; leer, wenn nichts fehlte.</returns>
    /// <exception cref="InvalidDataException">Die Datei ist kein JSON-Objekt (dann bleibt sie, wie sie ist).</exception>
    public static IReadOnlyList<string> Complete(string directory)
    {
        var path = Path.Combine(directory, FileName);
        var defaults = JsonSerializer.SerializeToNode(new AgentPolicy(), AgentPolicyJsonContext.Default.AgentPolicy)!.AsObject();
        var current = File.Exists(path)
            ? JsonNode.Parse(File.ReadAllText(path), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }) as JsonObject
              ?? throw new InvalidDataException($"{FileName} is not a JSON object.")
            : [];

        var missing = defaults.Select(p => p.Key).Where(key => !current.ContainsKey(key)).ToList();
        if (missing.Count == 0)
        {
            return [];
        }

        // Bekannte Schlüssel in fester Reihenfolge, dahinter, was sonst noch in der Datei stand.
        var completed = new JsonObject();
        foreach (var (key, value) in defaults)
        {
            completed[key] = (current.TryGetPropertyValue(key, out var existing) ? existing : value)?.DeepClone();
        }

        foreach (var (key, value) in current.Where(p => !defaults.ContainsKey(p.Key)))
        {
            completed[key] = value?.DeepClone();
        }

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            completed.WriteTo(writer);
        }

        // Erst daneben schreiben, dann tauschen: eine halb geschriebene policy.json ließe den Agent nicht mehr starten.
        var temp = path + ".tmp";
        File.WriteAllBytes(temp, [.. buffer.ToArray(), (byte)'\n']);
        if (!OperatingSystem.IsWindows() && File.Exists(path))
        {
            File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
        }

        File.Move(temp, path, overwrite: true);
        return missing;
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, WriteIndented = true, ReadCommentHandling = JsonCommentHandling.Skip)]
[JsonSerializable(typeof(AgentPolicy))]
public sealed partial class AgentPolicyJsonContext : JsonSerializerContext;
