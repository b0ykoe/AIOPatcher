using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AIOPatcher.Contracts;
using AIOPatcher.Server.Data;
using AIOPatcher.Server.Services.Security;
using Microsoft.EntityFrameworkCore;

namespace AIOPatcher.Server.Services;

/// <summary>Was die Prüfung der Auslöser von außen braucht.</summary>
/// <param name="OnlineWithin">Nur Hosts starten, die sich so kürzlich gemeldet haben; die übrigen warten, bis sie zurück sind.</param>
/// <param name="Features">null = alles an (Tests).</param>
public sealed record TriggerCheck(TimeSpan OnlineWithin, FeatureFlags? Features = null);

/// <summary>
/// Reaktive Patch-Pläne: starten von selbst, sobald etwas passiert (aktiv ausgenutzte Lücke, CVSS ab 9, neues Image …), und nur
/// für die betroffenen Hosts. Geprüft wird der gespeicherte Stand (Updates, CVE-Bewertung, Container), nicht ein Ereignisstrom:
/// So geht nichts verloren, wenn der Server gerade neu startet. Jedes Ereignis löst je Host einmal aus
/// (<see cref="RunbookTriggerHit"/>). Läuft im Takt der <see cref="RunbookEngine"/>, also unter deren Sperre.
/// </summary>
public static class ReactivePlans
{
    /// <summary>Wer reaktive Läufe anlegt (Audit-Log, Laufliste).</summary>
    public const string Actor = "trigger";

    public const int MaxTriggers = 20;
    public const int MaxDelayHours = 24 * 30;
    public const int MaxCooldownHours = 24 * 30;

    /// <summary>
    /// Kurz sammeln, bevor es losgeht: Eine neue Lücke trifft meist mehrere Hosts, die sich nacheinander melden. Ein gemeinsamer
    /// Lauf hält die Reihenfolge der Gruppen ein, lauter einzelne nicht.
    /// </summary>
    public static readonly TimeSpan Settle = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MaxSettle = TimeSpan.FromMinutes(30);

    /// <summary>
    /// So lange gilt ein verschwundenes Ereignis noch als dasselbe. Nach einem Scan fehlt einem Update die CVE-Zuordnung bis zum
    /// nächsten Abgleich; ohne Schonfrist wäre dieselbe Lücke danach "neu".
    /// </summary>
    public static readonly TimeSpan Grace = TimeSpan.FromHours(24);

    /// <summary>Zustände (Neustart nötig, Anzahl, Alter) tragen keine Kennung: nach dem Patchen gelten sie bald wieder als neu.</summary>
    public static readonly TimeSpan StateGrace = TimeSpan.FromHours(1);

    /// <summary>Verpasste Wartungsfenster zählen so lange.</summary>
    public static readonly TimeSpan MissedWithin = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Automatisch gestarteter Lauf (Zeitplan oder Auslöser), im Gegensatz zu "admin:…".</summary>
    public static bool IsAutomatic(string requestedBy) => requestedBy is AutoPatchScheduler.Actor or Actor;

    public static List<PlanTrigger> Parse(string? json)
    {
        if (string.IsNullOrEmpty(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<List<PlanTrigger>>(json, Json) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string? Serialize(IReadOnlyCollection<PlanTrigger> triggers) => triggers.Count == 0 ? null : JsonSerializer.Serialize(triggers, Json);

    /// <summary>Welche Auslöser es für diese Art Plan gibt.</summary>
    public static bool Supports(PlanTarget target, PlanTriggerKind kind) => kind switch
    {
        PlanTriggerKind.Kev or PlanTriggerKind.Ransomware or PlanTriggerKind.Cvss or PlanTriggerKind.Epss or PlanTriggerKind.MissedWindow => true,
        PlanTriggerKind.NewImage or PlanTriggerKind.ContainerUnhealthy or PlanTriggerKind.AppVersion => target == PlanTarget.Containers,
        _ => target == PlanTarget.System,
    };

    /// <summary>Erlaubte Schwelle je Art; null = die Art hat keine.</summary>
    public static (double Min, double Max)? Range(PlanTriggerKind kind) => kind switch
    {
        PlanTriggerKind.Cvss => (0.1, 10),
        PlanTriggerKind.Epss => (1, 100),
        PlanTriggerKind.SecurityCount => (1, 500),
        PlanTriggerKind.UpdateAge => (1, 365),
        _ => null,
    };

    /// <summary>Prüft die Auslöser der Eingabe; null = gültig.</summary>
    /// <param name="anyReboot">Darf mindestens eine Gruppe neu starten?</param>
    /// <param name="anyAppScripts">Startet mindestens eine Gruppe Update-Skripte von Apps?</param>
    public static string? Invalid(PlanTarget target, IReadOnlyList<PlanTrigger> triggers, bool anyReboot, bool anyAppScripts)
    {
        if (triggers.Count > MaxTriggers)
        {
            return L.T($"Höchstens {MaxTriggers} Auslöser.", $"At most {MaxTriggers} triggers.");
        }

        if (triggers.Select(t => t.Kind).Distinct().Count() != triggers.Count)
        {
            return L.T("Jeden Auslöser nur einmal angeben.", "Use each trigger only once.");
        }

        foreach (var trigger in triggers)
        {
            if (!Supports(target, trigger.Kind))
            {
                return L.T($"Den Auslöser „{trigger.Kind}“ gibt es für diese Art Plan nicht.", $"The trigger \"{trigger.Kind}\" does not exist for this kind of plan.");
            }

            if (Range(trigger.Kind) is { } range && !(trigger.Value >= range.Min && trigger.Value <= range.Max))
            {
                return L.T($"Auslöser „{trigger.Kind}“: Wert zwischen {Number(range.Min)} und {Number(range.Max)} angeben.",
                    $"Trigger \"{trigger.Kind}\": enter a value between {Number(range.Min)} and {Number(range.Max)}.");
            }

            if (trigger.Kind == PlanTriggerKind.Package
                && (ContainerPlans.SplitPatterns(trigger.Pattern) is not { Length: > 0 } patterns || !ContainerPlans.ValidPatterns(trigger.Pattern) || patterns.Any(p => p.Trim('*', '?').Length == 0)))
            {
                return L.T("Auslöser „Paket“: mindestens ein Muster angeben, z. B. openssh* oder KB5034441. Nur * allein ist nicht erlaubt.",
                    "Trigger \"package\": enter at least one pattern, e.g. openssh* or KB5034441. A bare * is not allowed.");
            }

            if (trigger.Kind == PlanTriggerKind.RebootRequired && !anyReboot)
            {
                return L.T("Der Auslöser „Neustart steht aus“ braucht eine Gruppe, die neu starten darf.", "The trigger \"reboot pending\" needs a group that may reboot.");
            }

            if (trigger.Kind == PlanTriggerKind.AppVersion && !anyAppScripts)
            {
                return L.T("Der Auslöser „Neue App-Version“ braucht eine Gruppe, in der „Auch Apps mit Update-Skript“ eingeschaltet ist.",
                    "The trigger \"new app version\" needs a group with \"Also apps with an update script\" switched on.");
            }
        }

        return null;
    }

    // --- Was trifft gerade zu? -----------------------------------------------------------------------

    /// <param name="Key">Woran man dasselbe Ereignis beim nächsten Mal erkennt.</param>
    /// <param name="Detail">Lesbar, für Lauf-Seite und Benachrichtigung.</param>
    public sealed record Match(Guid HostId, PlanTriggerKind Kind, string Key, string Detail, string? Container = null);

    /// <summary>
    /// Alle Ereignisse, die jetzt auf Mitglieder des Plans zutreffen. Es zählt nur, was ein Lauf auch beheben könnte: Updates im
    /// Umfang der Gruppe, nicht zurückgehalten; Container, die sich aktualisieren lassen. Der Plan muss nicht gespeichert sein
    /// (Vorschau im Editor), nur Gruppen samt Hosts geladen.
    /// </summary>
    public static async Task<List<Match>> MatchAsync(AppDbContext db, Runbook plan, DateTime now, CancellationToken ct)
    {
        var triggers = Parse(plan.Triggers).Where(t => Supports(plan.Target, t.Kind)).ToList();
        if (triggers.Count == 0)
        {
            return [];
        }

        var members = PatchPlans.Resolve([plan], await PatchPlans.HostInfosAsync(db, plan.Target, ct));
        if (members.Count == 0)
        {
            return [];
        }

        var waves = plan.Waves.ToDictionary(w => w.Id);
        var ids = members.Keys.ToList();
        var missed = triggers.Any(t => t.Kind == PlanTriggerKind.MissedWindow) ? await MissedWindowsAsync(db, plan.Target, ids, now, ct) : [];
        var cves = await CveFilter.LoadAsync(db, triggers, now, ct);
        return plan.Target == PlanTarget.Containers
            ? await MatchContainersAsync(db, triggers, ids, id => waves[members[id].GroupId], cves, missed, plan.Waves.Any(w => w.RunAppScripts), ct)
            : await MatchSystemAsync(db, triggers, ids, id => waves[members[id].GroupId], cves, missed, now, ct);
    }

    private static async Task<List<Match>> MatchSystemAsync(AppDbContext db, List<PlanTrigger> triggers, List<Guid> ids, Func<Guid, RunbookWave> waveOf, CveFilter cves,
        Dictionary<Guid, Guid> missed, DateTime now, CancellationToken ct)
    {
        var hosts = await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id)).Select(h => new { h.Id, h.SiteId, h.RebootRequired }).ToListAsync(ct);
        var updates = (await db.PendingUpdates.AsNoTracking().Where(u => ids.Contains(u.HostId)).ToListAsync(ct)).ToLookup(u => u.HostId);
        var holds = await HoldSet.LoadAsync(db, now, ct);
        var result = new List<Match>();
        foreach (var host in hosts)
        {
            var wave = waveOf(host.Id);
            var held = holds.PatternsFor(host.Id, host.SiteId);
            var open = updates[host.Id]
                .Where(u => (wave.Scope == PatchScope.All || u.IsSecurity) && !HoldSet.IsHeld(held, u.Name))
                .ToList();

            foreach (var update in open)
            {
                var package = PatchRules.KbOf(update.Name) ?? update.SourcePackage ?? update.Name;
                foreach (var cve in CveMapping.Split(update.Cves))
                {
                    result.AddRange(cves.Matching(host.Id, cve, cves.IsRated(update, cve))
                        .Select(m => new Match(host.Id, m.Kind, $"{m.Kind}|{cve}", $"{cve} ({m.Label}) in {package}")));
                }
            }

            foreach (var trigger in triggers)
            {
                switch (trigger.Kind)
                {
                    case PlanTriggerKind.SecurityUpdate:
                        result.AddRange(open.Where(u => u.IsSecurity).Select(u => new Match(host.Id, trigger.Kind, $"{trigger.Kind}|{u.Name}|{u.AvailableVersion}",
                            L.T($"Sicherheitsupdate {Versioned(u)}", $"security update {Versioned(u)}"))));
                        break;
                    case PlanTriggerKind.Package:
                        var patterns = ContainerPlans.SplitPatterns(trigger.Pattern);
                        result.AddRange(open.Where(u => HoldPatterns.IsHeld(patterns, u.Name, PatchRules.KbOf(u.Name), u.SourcePackage))
                            .Select(u => new Match(host.Id, trigger.Kind, $"{trigger.Kind}|{u.Name}|{u.AvailableVersion}", L.T($"Update {Versioned(u)}", $"update {Versioned(u)}"))));
                        break;
                    case PlanTriggerKind.SecurityCount when open.Count(u => u.IsSecurity) >= trigger.Value:
                        result.Add(new Match(host.Id, trigger.Kind, $"{trigger.Kind}", L.T($"mindestens {Number(trigger.Value)} Sicherheitsupdates offen",
                            $"at least {Number(trigger.Value)} security updates open")));
                        break;
                    case PlanTriggerKind.UpdateAge when trigger.Value is { } days && open.Any(u => now - u.FirstSeenAt >= TimeSpan.FromDays(days)):
                        result.Add(new Match(host.Id, trigger.Kind, $"{trigger.Kind}", L.T($"Updates seit mindestens {Number(days)} Tagen offen",
                            $"updates open for at least {Number(days)} days")));
                        break;
                    case PlanTriggerKind.RebootRequired when host.RebootRequired && wave.AllowReboot:
                        result.Add(new Match(host.Id, trigger.Kind, $"{trigger.Kind}", L.T("Neustart steht aus", "reboot pending")));
                        break;
                    case PlanTriggerKind.MissedWindow when open.Count > 0 && missed.TryGetValue(host.Id, out var jobId):
                        result.Add(MissedMatch(host.Id, jobId));
                        break;
                }
            }
        }

        return Distinct(result);

        static string Versioned(PendingUpdate u) => u.AvailableVersion is null ? u.Name : $"{u.Name} {u.AvailableVersion}";
    }

    private static async Task<List<Match>> MatchContainersAsync(AppDbContext db, List<PlanTrigger> triggers, List<Guid> ids, Func<Guid, RunbookWave> waveOf, CveFilter cves,
        Dictionary<Guid, Guid> missed, bool withApps, CancellationToken ct)
    {
        var candidates = await ContainerPlans.CandidatesAsync(db, ids, ct);
        var apps = await ContainerPlans.AppsAsync(db, withApps ? ids : [], ct);
        var imageIds = cves.Empty ? [] : candidates.SelectMany(g => g).Select(c => c.Container).Concat(apps.SelectMany(g => g).SelectMany(a => a.Containers))
            .Select(c => c.ImageId).OfType<string>().Distinct().ToList();
        var vulnerabilities = (await db.ImageVulnerabilities.AsNoTracking().Where(v => imageIds.Contains(v.ImageId)).ToListAsync(ct)).ToLookup(v => v.ImageId);
        var result = new List<Match>();
        foreach (var hostId in ids)
        {
            var wave = waveOf(hostId);
            var selection = ContainerPlans.Select(candidates[hostId], wave.ContainerInclude, wave.ContainerExclude, wave.IncludePortainerStacks);
            var open = selection.Agent.Concat(selection.Stacks.SelectMany(s => s.Candidates))
                .Select(c => (c.Container, Version: c.RemoteDigest, App: (ContainerPlans.App?)null))
                .ToList();
            if (wave.RunAppScripts)
            {
                // Apps mit Update-Skript: Bei einer neuen Version zählt jeder Container, aktualisiert wird die App als Ganzes
                foreach (var app in apps[hostId].Where(a => a.Blocker is null && ContainerPlans.Matches(wave.ContainerInclude, wave.ContainerExclude, a)))
                {
                    open.AddRange(app.Containers.Select(c => (c, app.Available!, (ContainerPlans.App?)app)));
                    if (triggers.Any(t => t.Kind == PlanTriggerKind.AppVersion))
                    {
                        result.Add(new Match(hostId, PlanTriggerKind.AppVersion, $"{PlanTriggerKind.AppVersion}|{app.Recipe}|{app.Project}|{app.Available}", app.NewVersion, app.Container.Name));
                    }
                }
            }

            foreach (var (container, version, app) in open)
            {
                // Digest bzw. Version gehört zum Schlüssel: Schließt das neue Image die Lücke nicht, ist das übernächste einen neuen Versuch wert.
                Match For(PlanTriggerKind kind, string id, string detail) => new(hostId, kind, $"{kind}|{id}{container.Name}|{version}", detail, container.Name);

                foreach (var v in vulnerabilities[container.ImageId ?? ""])
                {
                    result.AddRange(cves.Matching(hostId, v.CveId, cves.IsRated(v))
                        .Select(m => For(m.Kind, $"{v.CveId}|", L.T($"{v.CveId} ({m.Label}) in {v.Package}, Image {container.Image}", $"{v.CveId} ({m.Label}) in {v.Package}, image {container.Image}"))));
                }

                foreach (var trigger in triggers)
                {
                    switch (trigger.Kind)
                    {
                        case PlanTriggerKind.NewImage when app is null:
                            result.Add(For(trigger.Kind, "", L.T($"neues Image {container.Image}", $"new image {container.Image}")));
                            break;
                        // Gestoppte zählen nicht: Ein Update legt sie nur neu an und startet sie nicht
                        case PlanTriggerKind.ContainerUnhealthy when container.State == "restarting" || (container.State == "running" && container.Health == "unhealthy"):
                            result.Add(For(trigger.Kind, "", container.State == "restarting"
                                ? L.T($"{container.Name} startet immer wieder neu", $"{container.Name} keeps restarting")
                                : L.T($"{container.Name} ist „unhealthy“", $"{container.Name} is unhealthy")));
                            break;
                        case PlanTriggerKind.MissedWindow when missed.TryGetValue(hostId, out var jobId):
                            result.Add(MissedMatch(hostId, jobId) with { Key = $"{trigger.Kind}|{jobId}|{container.Name}", Container = container.Name });
                            break;
                    }
                }
            }
        }

        return Distinct(result);
    }

    private static Match MissedMatch(Guid hostId, Guid jobId) =>
        new(hostId, PlanTriggerKind.MissedWindow, $"{PlanTriggerKind.MissedWindow}|{jobId}", L.T("Wartungsfenster verpasst", "maintenance window missed"));

    private static List<Match> Distinct(IEnumerable<Match> matches) =>
        matches.Select(m => m with { Key = Cut(m.Key, 700), Detail = Cut(m.Detail, 400) }).DistinctBy(m => (m.HostId, m.Key)).ToList();

    /// <summary>Hosts, deren letzter Job dieser Art verfallen ist, weil sie sich im Fenster nicht gemeldet haben (Host → Job).</summary>
    private static async Task<Dictionary<Guid, Guid>> MissedWindowsAsync(AppDbContext db, PlanTarget target, List<Guid> ids, DateTime now, CancellationToken ct)
    {
        var since = now - MissedWithin;
        var type = target == PlanTarget.Containers ? JobType.ContainerUpdate : JobType.Patch;
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => ids.Contains(j.HostId) && j.Type == type && j.CreatedAt >= since)
            .Select(j => new { j.Id, j.HostId, j.Status, j.CreatedAt, j.StartedAt, j.FinishedAt, j.NotAfter })
            .ToListAsync(ct);
        return jobs.GroupBy(j => j.HostId)
            .Select(g => g.OrderByDescending(j => j.CreatedAt).First())
            .Where(j => j is { Status: JobStatus.Cancelled, StartedAt: null, NotAfter: not null, FinishedAt: not null } && j.FinishedAt >= j.NotAfter)
            .ToDictionary(j => j.HostId, j => j.Id);
    }

    /// <summary>CVEs, auf die einer der Auslöser passt, ohne hingenommene und solche, die Debian als unwichtig führt (außer, sie werden aktiv ausgenutzt).</summary>
    private sealed class CveFilter(List<PlanTrigger> triggers, Dictionary<string, CveInfo> infos, List<VulnerabilityAck> acks, HashSet<(string Source, string Cve)> unimportant, DateTime now)
    {
        public bool Empty => infos.Count == 0;

        public static async Task<CveFilter> LoadAsync(AppDbContext db, List<PlanTrigger> all, DateTime now, CancellationToken ct)
        {
            var triggers = all.Where(t => t.Kind is PlanTriggerKind.Kev or PlanTriggerKind.Ransomware or PlanTriggerKind.Cvss or PlanTriggerKind.Epss).ToList();
            if (triggers.Count == 0)
            {
                return new CveFilter(triggers, [], [], [], now);
            }

            var kev = triggers.Any(t => t.Kind is PlanTriggerKind.Kev or PlanTriggerKind.Ransomware);
            var cvss = triggers.FirstOrDefault(t => t.Kind == PlanTriggerKind.Cvss)?.Value;
            var epss = triggers.FirstOrDefault(t => t.Kind == PlanTriggerKind.Epss)?.Value / 100;
            var infos = await db.CveInfos.AsNoTracking()
                .Where(c => (kev && c.IsKev) || (cvss != null && c.Cvss >= cvss) || (epss != null && c.Epss >= epss))
                .ToListAsync(ct);
            return new CveFilter(triggers, infos.DistinctBy(c => c.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase),
                await db.VulnerabilityAcks.AsNoTracking().ToListAsync(ct),
                await DebianTracker.UnimportantAsync(db, infos.Where(c => !c.IsKev).Select(c => c.Id).ToList(), ct), now);
        }

        /// <summary>Debians Urteil gilt nur, wenn Debian das Paket gebaut hat, nicht für das gleichnamige aus Ubuntu oder Alpine.</summary>
        public bool IsRated(PendingUpdate u, string cve) => VulnStates.IsRated(u, cve, unimportant);

        /// <inheritdoc cref="IsRated(PendingUpdate, string)"/>
        public bool IsRated(ImageVulnerability v) => VulnStates.IsRated(v, unimportant);

        /// <summary>Passende Auslöser; alle tragen denselben Text, damit eine Lücke mit zwei Gründen einmal erwähnt wird.</summary>
        /// <param name="rated">Debian hält die Lücke bei diesem Paket für unwichtig.</param>
        public IEnumerable<(PlanTriggerKind Kind, string Label)> Matching(Guid hostId, string cve, bool rated)
        {
            if (!infos.TryGetValue(cve, out var info)
                || acks.Any(a => a.CveId.Equals(cve, StringComparison.OrdinalIgnoreCase) && a.Covers(hostId, now, fixAvailable: true)) // hier geht es nur um vorhandene Updates
                || (!info.IsKev && rated))
            {
                return [];
            }

            var labels = new List<(PlanTriggerKind Kind, string Label)>();
            foreach (var trigger in triggers)
            {
                switch (trigger.Kind)
                {
                    case PlanTriggerKind.Kev when info.IsKev:
                        labels.Add((trigger.Kind, L.T("aktiv ausgenutzt", "actively exploited")));
                        break;
                    case PlanTriggerKind.Ransomware when info is { IsKev: true, KevRansomware: true }:
                        labels.Add((trigger.Kind, "Ransomware"));
                        break;
                    case PlanTriggerKind.Cvss when info.Cvss >= trigger.Value:
                        labels.Add((trigger.Kind, $"CVSS {Number(info.Cvss)}"));
                        break;
                    case PlanTriggerKind.Epss when info.Epss is { } epss && epss >= trigger.Value / 100:
                        labels.Add((trigger.Kind, $"EPSS {Number(Math.Round(epss * 100))} %"));
                        break;
                }
            }

            var text = string.Join(", ", labels.Select(l => l.Label));
            return labels.Select(l => (l.Kind, text)).ToList();
        }
    }

    // --- Merken, was schon behandelt ist --------------------------------------------------------------

    /// <summary>
    /// Gleicht die gespeicherten Ereignisse des Plans mit dem Stand ab: neue dazu, verschwundene nach der Schonfrist weg.
    /// Speichert nicht selbst. Rückgabe: alle, die gerade zutreffen.
    /// </summary>
    /// <param name="known">Neue gleich als behandelt eintragen (beim Speichern des Plans: was schon offen war, löst nicht aus).</param>
    public static async Task<List<RunbookTriggerHit>> SyncAsync(AppDbContext db, Guid planId, IReadOnlyList<Match> matches, bool known, DateTime now, CancellationToken ct)
    {
        var stored = await db.RunbookTriggerHits.Where(h => h.RunbookId == planId).ToListAsync(ct);
        var byKey = stored.ToDictionary(h => (h.HostId, h.Key));
        var current = new List<RunbookTriggerHit>();
        foreach (var match in matches)
        {
            if (!byKey.TryGetValue((match.HostId, match.Key), out var hit))
            {
                db.RunbookTriggerHits.Add(hit = new RunbookTriggerHit
                {
                    RunbookId = planId, HostId = match.HostId, Key = match.Key, Kind = match.Kind, Detail = match.Detail, Container = match.Container,
                    FirstSeenAt = now, HandledAt = known ? now : null,
                });
            }
            else if (hit.GoneSince is { } gone && now - gone > GraceOf(hit.Kind))
            {
                hit.FirstSeenAt = now;
                hit.HandledAt = known ? now : null;
                hit.RunId = null;
            }

            hit.GoneSince = null;
            hit.Detail = match.Detail;
            current.Add(hit);
        }

        foreach (var hit in stored.Except(current))
        {
            hit.GoneSince ??= now;
            if (now - hit.GoneSince > GraceOf(hit.Kind))
            {
                db.RunbookTriggerHits.Remove(hit);
            }
        }

        return current;
    }

    private static TimeSpan GraceOf(PlanTriggerKind kind) =>
        kind is PlanTriggerKind.SecurityCount or PlanTriggerKind.UpdateAge or PlanTriggerKind.RebootRequired or PlanTriggerKind.ContainerUnhealthy ? StateGrace : Grace;

    /// <summary>
    /// Nach dem Speichern eines Plans: Was schon offen war, gilt als bekannt und löst nicht aus, außer es ist ausdrücklich
    /// gewünscht (dann auch, wofür schon einmal ein Lauf gestartet ist; der Abstand je Host gilt weiter). Abgeschaltete Auslöser
    /// vergessen alles, damit beim Einschalten nicht Altes losbricht. Speichert nicht selbst; nur unter der Sperre der Engine aufrufen.
    /// </summary>
    public static async Task ArmAsync(AppDbContext db, Runbook plan, bool includeExisting, DateTime now, CancellationToken ct)
    {
        if (!plan.Reactive || !plan.TriggersEnabled)
        {
            db.RunbookTriggerHits.RemoveRange(await db.RunbookTriggerHits.Where(h => h.RunbookId == plan.Id).ToListAsync(ct));
            return;
        }

        var current = await SyncAsync(db, plan.Id, await MatchAsync(db, plan, now, ct), known: !includeExisting, now, ct);
        if (includeExisting)
        {
            foreach (var hit in current)
            {
                hit.HandledAt = null;
                hit.RunId = null;
            }
        }
    }

    // --- Auslösen --------------------------------------------------------------------------------------

    /// <summary>Prüft alle scharfen Pläne und legt fällige Läufe an. Speichert nicht selbst.</summary>
    public static async Task EvaluateAsync(AppDbContext db, TriggerCheck check, TimeZoneInfo zone, DateTime now, CancellationToken ct)
    {
        var plans = await db.Runbooks
            .Include(r => r.Waves).ThenInclude(w => w.Hosts)
            .Where(r => r.Reactive && r.TriggersEnabled && r.Triggers != null)
            .OrderBy(r => r.CreatedAt)
            .AsSplitQuery()
            .ToListAsync(ct);
        foreach (var plan in plans)
        {
            var current = await SyncAsync(db, plan.Id, await MatchAsync(db, plan, now, ct), known: false, now, ct);
            await ReopenMissedAsync(db, current, ct);
            var open = current.Where(h => h.HandledAt is null).ToList();
            plan.LastWindowNote = open.Count == 0 ? null : await TryStartAsync(db, plan, open, check, zone, now, ct);
        }
    }

    /// <summary>Startet einen Lauf für die fälligen Ereignisse. Rückgabe: worauf der Plan noch wartet, fürs Dashboard (null = auf nichts).</summary>
    private static async Task<string?> TryStartAsync(AppDbContext db, Runbook plan, List<RunbookTriggerHit> open, TriggerCheck check, TimeZoneInfo zone, DateTime now, CancellationToken ct)
    {
        var needed = plan.Target == PlanTarget.Containers ? Feature.AppUpdates : Feature.PatchJobs;
        if (check.Features?.IsOn(needed) == false)
        {
            return FeatureFlags.DisabledMessage(needed);
        }

        if (now - open.Max(h => h.FirstSeenAt) < Settle && now - open.Min(h => h.FirstSeenAt) < MaxSettle)
        {
            return L.T("Ausgelöst, startet gleich (sammelt noch weitere Hosts).", "Triggered, starting shortly (collecting further hosts).");
        }

        var due = open.Where(h => now - h.FirstSeenAt >= TimeSpan.FromHours(plan.TriggerDelayHours)).ToList();
        if (due.Count == 0)
        {
            return L.T($"Ausgelöst, startet nach {plan.TriggerDelayHours} Std. Wartezeit.", $"Triggered, starting after the {plan.TriggerDelayHours} h delay.");
        }

        var waiting = new List<string>();
        if (plan is { Target: PlanTarget.Containers, TriggerDelayHours: > 0 }
            && await TooFreshStacksAsync(db, due, TimeSpan.FromHours(plan.TriggerDelayHours), now, ct) is { Count: > 0 } fresh)
        {
            due = due.Where(h => !fresh.ContainsKey((h.HostId, h.Container ?? ""))).ToList();
            var names = Names(fresh.Values.Distinct());
            waiting.Add(L.T($"Wartezeit für noch neuere Images im selben Stack ({names})", $"delay for even newer images in the same stack ({names})"));
        }

        DateTime? notAfter = null;
        if (plan.ScheduleEnabled)
        {
            if (MaintenanceWindow.Current(plan.ScheduleDays, plan.ScheduleStart, plan.ScheduleDurationMinutes, now, zone) is not { } window)
            {
                return L.T("Ausgelöst, wartet auf das Zeitfenster.", "Triggered, waiting for the time window.");
            }

            notAfter = window.EndUtc;
        }

        if (await db.RunbookRuns.AnyAsync(r => r.RunbookId == plan.Id && (r.Status == RunStatus.Running || r.Status == RunStatus.WaitingApproval || r.Status == RunStatus.Paused), ct))
        {
            return L.T("Ausgelöst, wartet auf das Ende des laufenden Laufs.", "Triggered, waiting for the current run to finish.");
        }

        var ids = due.Select(h => h.HostId).Distinct().ToList();
        var hosts = await db.Hosts.AsNoTracking().Where(h => ids.Contains(h.Id)).Select(h => new { h.Id, h.Name, h.SiteId, h.LastSeenAt }).ToDictionaryAsync(h => h.Id, ct);

        var offline = hosts.Values.Where(h => h.LastSeenAt is null || now - h.LastSeenAt > check.OnlineWithin).ToList();
        if (offline.Count > 0)
        {
            waiting.Add($"offline: {Names(offline.Select(h => h.Name))}");
        }

        var blocked = offline.Select(h => h.Id).ToHashSet();
        if (!plan.IgnoreFreezes)
        {
            foreach (var site in hosts.Values.Where(h => !blocked.Contains(h.Id)).GroupBy(h => h.SiteId).ToList())
            {
                if (await PatchRules.ActiveFreezeAsync(db, site.Key, now, ct) is { } freeze)
                {
                    waiting.Add(PatchRules.FreezeNote(freeze).TrimEnd('.'));
                    blocked.UnionWith(site.Select(h => h.Id));
                }
            }
        }

        // Nur Einträge zählen, bei denen wirklich etwas lief: Übersprungene und verfallene wurden ja nicht gepatcht
        var since = now - TimeSpan.FromHours(plan.TriggerCooldownHours);
        var patched = await db.RunbookRunItems.AsNoTracking()
            .Where(i => i.Run!.RunbookId == plan.Id && i.HostId != null && ids.Contains(i.HostId.Value) && i.StartedAt > since
                        && !db.Jobs.Any(j => j.Id == i.JobId && j.Status == JobStatus.Cancelled && j.StartedAt == null)
                        && !(i.JobId == null && db.StackUpdateJobs.Any(s => s.RunItemId == i.Id)
                             && !db.StackUpdateJobs.Any(s => s.RunItemId == i.Id && (s.Status == JobStatus.Running || s.Status == JobStatus.Succeeded || s.Status == JobStatus.Failed))))
            .Select(i => i.HostId!.Value)
            .Distinct()
            .ToListAsync(ct);
        var recent = patched.Where(id => hosts.ContainsKey(id) && blocked.Add(id)).ToList();
        if (recent.Count > 0)
        {
            var names = Names(recent.Select(id => hosts[id].Name));
            waiting.Add(L.T($"erst vor Kurzem gepatcht: {names}", $"patched only recently: {names}"));
        }

        var rest = waiting.Count == 0 ? null : L.T($"Ausgelöst, wartet noch: {string.Join("; ", waiting)}.", $"Triggered, still waiting: {string.Join("; ", waiting)}.");
        var ready = due.Where(h => hosts.ContainsKey(h.HostId) && !blocked.Contains(h.HostId)).ToLookup(h => h.HostId);
        if (ready.Count == 0)
        {
            return rest;
        }

        // Je Host nur so viele Container, wie in einen Auftrag passen; die übrigen bleiben offen
        var containers = ready.ToDictionary(g => g.Key, g => ContainerPlans.TakeForJob(g.Select(h => h.Container).OfType<string>().Distinct().Order(StringComparer.OrdinalIgnoreCase)));
        var fire = ready.SelectMany(g => g).Where(h => h.Container is null || containers[h.HostId].Contains(h.Container)).ToList();
        var scope = new RunbookEngine.RunScope(
            containers.ToDictionary(c => c.Key, c => plan.Target == PlanTarget.Containers ? string.Join(',', c.Value) : null),
            Reason(fire, h => NameOf(h, hosts[h.HostId].Name)));
        RunbookRun run;
        try
        {
            run = await RunbookEngine.StartRunAsync(db, plan.Id, Actor, now, notAfter, ct, scope);
        }
        catch (InvalidOperationException ex)
        {
            return L.T($"Nicht gestartet: {ex.Message}", $"Not started: {ex.Message}");
        }

        foreach (var hit in fire)
        {
            hit.HandledAt = now;
            hit.RunId = run.Id;
        }

        db.AuditEntries.Add(new AuditEntry { Actor = Actor, Action = "runbook.triggered", Details = Cut($"{plan.Name}: {scope.Reason}", 1000) });
        return rest;
    }

    /// <summary>
    /// Portainer zieht immer alle Images eines Stacks: Solange eines davon jünger ist als die Wartezeit des Plans, wartet der
    /// ganze Stack, sonst käme es am Plan vorbei mit. Rückgabe: betroffene Container mit dem Namen ihres Stacks.
    /// </summary>
    private static async Task<Dictionary<(Guid HostId, string Container), string>> TooFreshStacksAsync(AppDbContext db, List<RunbookTriggerHit> due, TimeSpan delay, DateTime now, CancellationToken ct)
    {
        var candidates = await ContainerPlans.CandidatesAsync(db, due.Select(h => h.HostId).Distinct().ToList(), ct);
        return candidates.SelectMany(g => g)
            .Where(c => c.Stack?.Containers.Any(s => s.Outdated == true && now - s.Since < delay) == true
                        && due.Any(h => h.HostId == c.Container.HostId && h.Container == c.Container.Name))
            .ToDictionary(c => (c.Container.HostId, c.Container.Name), c => c.Stack!.Name);
    }

    /// <summary>
    /// Ereignisse wieder öffnen, deren Lauf den Host nicht mehr erreicht hat, weil das Zeitfenster vorbei war. Sie kommen im
    /// nächsten Fenster dran, wie bei geplanten Läufen auch.
    /// </summary>
    private static async Task ReopenMissedAsync(AppDbContext db, List<RunbookTriggerHit> current, CancellationToken ct)
    {
        var runIds = current.Where(h => h.HandledAt is not null && h.RunId is not null).Select(h => h.RunId!.Value).Distinct().ToList();
        if (runIds.Count == 0)
        {
            return;
        }

        var missed = (await db.RunbookRunItems.AsNoTracking()
                .Where(i => runIds.Contains(i.RunId) && i.HostId != null && i.Run!.NotAfter != null && i.Run.FinishedAt != null && i.Run.Status != RunStatus.Cancelled
                            && i.FinishedAt >= i.Run.NotAfter
                            && ((i.Status == RunItemStatus.Skipped && i.JobId == null)
                                || (i.Status == RunItemStatus.Failed && (db.Jobs.Any(j => j.Id == i.JobId && j.Status == JobStatus.Cancelled && j.StartedAt == null)
                                                                         || db.StackUpdateJobs.Any(s => s.RunItemId == i.Id && s.Status == JobStatus.Cancelled && s.StartedAt == null)))))
                .Select(i => new { i.RunId, HostId = i.HostId!.Value })
                .ToListAsync(ct))
            .Select(i => (i.RunId, i.HostId)).ToHashSet();
        foreach (var hit in current.Where(h => h.RunId is { } runId && missed.Contains((runId, h.HostId))))
        {
            hit.HandledAt = null;
            hit.RunId = null;
        }
    }

    /// <summary>"CVE-2026-1234 (aktiv ausgenutzt) in openssl: web01, web02; …", aktiv Ausgenutztes zuerst, dann nach Zahl der Hosts.</summary>
    public static string Reason(IReadOnlyCollection<RunbookTriggerHit> hits, Func<RunbookTriggerHit, string> nameOf)
    {
        var groups = hits.GroupBy(h => h.Detail)
            .Select(g => (Detail: g.Key, Exploited: g.Any(h => h.Kind is PlanTriggerKind.Kev or PlanTriggerKind.Ransomware), Names: g.Select(nameOf).Distinct().ToList()))
            .OrderByDescending(g => g.Exploited)
            .ThenByDescending(g => g.Names.Count)
            .ThenBy(g => g.Detail, StringComparer.Ordinal)
            .ToList();
        var text = string.Join("; ", groups.Take(5).Select(g => $"{g.Detail}: {Names(g.Names)}"));
        return groups.Count > 5 ? Cut(text, 950) + L.T($"; und {groups.Count - 5} weitere", $"; and {groups.Count - 5} more") : Cut(text, 1000);
    }

    /// <summary>Bei einer neuen App-Version nur der Host: Der Container steht dort für die ganze App und steckt schon im Text.</summary>
    public static string NameOf(RunbookTriggerHit hit, string host) => hit.Container is null || hit.Kind == PlanTriggerKind.AppVersion ? host : $"{host}/{hit.Container}";

    private static string Names(IEnumerable<string> names)
    {
        var sorted = names.Order(StringComparer.OrdinalIgnoreCase).ToList();
        return string.Join(", ", sorted.Take(8)) + (sorted.Count > 8 ? $" +{sorted.Count - 8}" : "");
    }

    private static string Number(double? value) => (value ?? 0).ToString("0.##", CultureInfo.InvariantCulture);

    private static string Cut(string value, int max) => value.Length > max ? value[..(max - 1)] + "…" : value;
}
