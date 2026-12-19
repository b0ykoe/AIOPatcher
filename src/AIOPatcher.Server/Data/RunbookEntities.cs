using AIOPatcher.Contracts;

namespace AIOPatcher.Server.Data;

public enum RunbookFailurePolicy
{
    /// <summary>Laufende Welle zu Ende führen, dann anhalten.</summary>
    FinishWaveThenPause,

    /// <summary>Sofort keine weiteren Hosts mehr starten, dann anhalten.</summary>
    StopImmediately,

    /// <summary>
    /// Weitermachen: fehlgeschlagene Hosts bleiben markiert, die nächste Gruppe startet trotzdem; am Ende meldet der Lauf
    /// „fehlgeschlagen“ mit der Zahl der Fehler. Für Patchdays, die nicht an einem einzelnen Host hängen bleiben sollen.
    /// </summary>
    ContinueAndReport,
}

/// <summary>Was ein Plan aktualisiert. Je Art gibt es eigene Mitgliedschaften: Ein Host kann in einem Plan je Art sein.</summary>
public enum PlanTarget
{
    /// <summary>Updates des Betriebssystems (apt, Windows Update).</summary>
    System,

    /// <summary>Docker-Container mit neuem Image (Compose: pull + up).</summary>
    Containers,
}

/// <summary>Ereignis, das einen reaktiven Plan startet. Der Name steht als Text in der Datenbank, also nicht umbenennen.</summary>
public enum PlanTriggerKind
{
    /// <summary>Ein Update (bzw. neues Image) gibt es für eine Lücke aus dem CISA-KEV-Katalog: Sie wird aktiv ausgenutzt.</summary>
    Kev,

    /// <summary>Wie <see cref="Kev"/>, aber nur Lücken, die laut CISA in Ransomware-Kampagnen vorkommen.</summary>
    Ransomware,

    /// <summary>CVSS-Basiswert der Lücke mindestens so hoch (0..10).</summary>
    Cvss,

    /// <summary>EPSS (Wahrscheinlichkeit einer Ausnutzung in 30 Tagen) mindestens so viele Prozent.</summary>
    Epss,

    /// <summary>Ein neues Sicherheitsupdate ist da.</summary>
    SecurityUpdate,

    /// <summary>Update für ein bestimmtes Paket (Muster mit * und ?).</summary>
    Package,

    /// <summary>Mindestens so viele Sicherheitsupdates offen.</summary>
    SecurityCount,

    /// <summary>Ein Update liegt seit mindestens so vielen Tagen herum.</summary>
    UpdateAge,

    /// <summary>Neustart steht aus.</summary>
    RebootRequired,

    /// <summary>Der Host hat sein Wartungsfenster verpasst (war offline) und ist wieder da.</summary>
    MissedWindow,

    /// <summary>Container: In der Registry liegt ein neues Image.</summary>
    NewImage,

    /// <summary>Container: "unhealthy" oder startet immer wieder neu, und es gibt ein neues Image.</summary>
    ContainerUnhealthy,

    /// <summary>Container: Für eine App mit eigenem Update-Skript (z. B. mailcow) gibt es eine neue Version.</summary>
    AppVersion,
}

/// <summary>Ein Auslöser eines reaktiven Plans; mehrere sind mit ODER verknüpft.</summary>
/// <param name="Value">Schwelle (CVSS, EPSS in Prozent, Anzahl, Tage), je nach Art.</param>
/// <param name="Pattern">Paketmuster, kommagetrennt (nur <see cref="PlanTriggerKind.Package"/>).</param>
public sealed record PlanTrigger(PlanTriggerKind Kind, double? Value = null, string? Pattern = null);

/// <summary>Ablauf: benannter Plan aus Wellen, optional mit eigenem Wartungsfenster.</summary>
public sealed class Runbook
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string? Description { get; set; }
    public RunbookFailurePolicy FailurePolicy { get; set; } = RunbookFailurePolicy.FinishWaveThenPause;

    // Zeitplan (wie Host-Auto-Patch). Hosts eines geplanten Ablaufs sind vom Host-Auto-Patch ausgenommen.
    public bool ScheduleEnabled { get; set; }
    public MaintenanceDays ScheduleDays { get; set; } = MaintenanceDays.None;
    public TimeOnly ScheduleStart { get; set; } = new(3, 0);
    public int ScheduleDurationMinutes { get; set; } = 240;
    public DateTime? LastWindowStart { get; set; }
    public string? LastWindowNote { get; set; }

    /// <summary>Betriebssystem oder Docker-Container.</summary>
    public PlanTarget Target { get; set; } = PlanTarget.System;

    /// <summary>
    /// Reaktiv: startet bei Ereignissen (<see cref="Triggers"/>) statt nach Zeitplan und nur für die betroffenen Hosts. Nimmt
    /// keinen Host aus anderen Plänen. Der Zeitplan ist dann das Zeitfenster, in dem gestartet werden darf (aus = jederzeit).
    /// </summary>
    public bool Reactive { get; set; }

    /// <summary>Reaktiv: Auslöser sind scharf (aus = nur von Hand starten).</summary>
    public bool TriggersEnabled { get; set; }

    /// <summary>Auslöser als JSON (Liste von <see cref="PlanTrigger"/>), siehe <see cref="Services.ReactivePlans.Parse"/>.</summary>
    public string? Triggers { get; set; }

    /// <summary>Reaktiv: erst so viele Stunden nach dem Ereignis starten (z. B. andere ein neues Image testen lassen).</summary>
    public int TriggerDelayHours { get; set; }

    /// <summary>Reaktiv: denselben Host frühestens nach so vielen Stunden erneut patchen. Ereignisse dazwischen warten.</summary>
    public int TriggerCooldownHours { get; set; } = 12;

    /// <summary>Reaktiv: auch während einer Patchpause starten (Notfall-Pläne).</summary>
    public bool IgnoreFreezes { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public List<RunbookWave> Waves { get; set; } = [];
    public List<RunbookRun> Runs { get; set; } = [];
}

public sealed class RunbookWave
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunbookId { get; set; }
    public Runbook? Runbook { get; set; }

    public int Order { get; set; }
    public required string Name { get; set; }
    public PatchScope Scope { get; set; } = PatchScope.Security;
    public bool AllowReboot { get; set; }

    /// <summary>Nach den Updates alte Kernelpakete entfernen (nur apt; der Host muss "allowSystemChanges" erlauben).</summary>
    public bool RemoveOldKernels { get; set; }

    /// <summary>Vor dieser Welle auf Freigabe im Dashboard warten (z. B. vor dem PVE-Host).</summary>
    public bool RequireApproval { get; set; }

    /// <summary>Vor dem Patch einen Snapshot über Proxmox bzw. Hetzner Cloud anlegen (Host braucht eine Zuordnung).</summary>
    public bool SnapshotBeforePatch { get; set; }

    /// <summary>Vorbedingung: letztes Backup (Proxmox/PBS bzw. Hetzner-Backup) höchstens so viele Stunden alt. null = keine Prüfung.</summary>
    public int? RequireBackupWithinHours { get; set; }

    /// <summary>Nach dieser Gruppe so viele Minuten warten, bevor die nächste startet (z. B. Test-Host beobachten).</summary>
    public int? PauseAfterMinutes { get; set; }

    /// <summary>Regel: Hosts mit einem dieser Tags (kommagetrennt) gehören dazu; neue Hosts mit dem Tag automatisch.</summary>
    public string? MemberTags { get; set; }

    /// <summary>Regel: Hosts dieser Site (zusammen mit Tags: beides muss passen).</summary>
    public Guid? MemberSiteId { get; set; }

    /// <summary>Regel: alle Hosts, die sonst in keinem Plan sind.</summary>
    public bool IncludeOthers { get; set; }

    /// <summary>Container-Plan: nur Container, deren Name, Image oder Compose-Projekt auf ein Muster passt (kommagetrennt); null = alle.</summary>
    public string? ContainerInclude { get; set; }

    /// <summary>Container-Plan: diese Container nie (Muster wie <see cref="ContainerInclude"/>), z. B. Datenbanken.</summary>
    public string? ContainerExclude { get; set; }

    /// <summary>
    /// Container-Plan: auch Apps mit eigenem Update-Skript (z. B. mailcow), wenn es eine neue Version gibt. Aus, weil das Skript
    /// die ganze App stoppt und neu startet.
    /// </summary>
    public bool RunAppScripts { get; set; }

    /// <summary>Container-Plan: auch Portainer-Stacks, neu ausgerollt über die Portainer-API (immer der ganze Stack).</summary>
    public bool IncludePortainerStacks { get; set; }

    /// <summary>Explizit gewählte Hosts (haben Vorrang vor Regeln anderer Pläne).</summary>
    public List<RunbookWaveHost> Hosts { get; set; } = [];
}

public sealed class RunbookWaveHost
{
    public Guid WaveId { get; set; }
    public RunbookWave? Wave { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }
}

public enum RunStatus
{
    Running,
    WaitingApproval,
    Paused,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>Eine Ausführung eines Ablaufs. Wellen und Hosts werden beim Start eingefroren (Lauf-Einträge).</summary>
public sealed class RunbookRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RunbookId { get; set; }
    public Runbook? Runbook { get; set; }

    public RunStatus Status { get; set; } = RunStatus.Running;
    public required string RequestedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAt { get; set; }

    /// <summary>Welle, die gerade läuft bzw. als Nächstes startet.</summary>
    public int CurrentWave { get; set; }

    /// <summary>Geplanter Lauf: Ende des Wartungsfensters. Danach startet keine neue Welle mehr.</summary>
    public DateTime? NotAfter { get; set; }

    public RunbookFailurePolicy FailurePolicy { get; set; }
    public string? Message { get; set; }

    /// <summary>Welle, deren Fehler per "Fortsetzen" bestätigt wurden (dort wird nicht erneut angehalten).</summary>
    public int? AcknowledgedWave { get; set; }

    /// <summary>Pause zwischen Gruppen: die nächste Gruppe startet frühestens dann.</summary>
    public DateTime? ResumeAt { get; set; }

    public PlanTarget Target { get; set; } = PlanTarget.System;

    /// <summary>Reaktiver Lauf: was ihn ausgelöst hat, z. B. "CVE-2026-1234 (aktiv ausgenutzt): web01, web02".</summary>
    public string? TriggerReason { get; set; }

    public List<RunbookRunWave> Waves { get; set; } = [];
    public List<RunbookRunItem> Items { get; set; } = [];
}

/// <summary>Eingefrorene Wellen-Einstellungen eines Laufs (spätere Änderungen am Ablauf wirken nicht rückwirkend).</summary>
public sealed class RunbookRunWave
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public RunbookRun? Run { get; set; }

    public int Order { get; set; }
    public required string Name { get; set; }
    public PatchScope Scope { get; set; }
    public bool AllowReboot { get; set; }
    public bool RemoveOldKernels { get; set; }
    public bool RequireApproval { get; set; }
    public bool Approved { get; set; }
    public bool SnapshotBeforePatch { get; set; }
    public int? RequireBackupWithinHours { get; set; }
    public int? PauseAfterMinutes { get; set; }
    public string? ContainerInclude { get; set; }
    public string? ContainerExclude { get; set; }
    public bool RunAppScripts { get; set; }
    public bool IncludePortainerStacks { get; set; }
}

public enum RunItemStatus
{
    Pending,

    /// <summary>Vorbereitung vor dem Patch: Snapshot läuft.</summary>
    Preparing,
    Running,
    Verifying,
    Succeeded,
    Failed,
    Skipped,
}

public sealed class RunbookRunItem
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public RunbookRun? Run { get; set; }

    public int WaveOrder { get; set; }

    /// <summary>null, wenn der Host inzwischen gelöscht wurde.</summary>
    public Guid? HostId { get; set; }
    public ManagedHost? Host { get; set; }

    /// <summary>Reaktiver Container-Lauf: nur diese Container (kommagetrennt); null = alle der Gruppe mit neuem Image.</summary>
    public string? Containers { get; set; }

    /// <summary>Name zum Zeitpunkt des Starts (bleibt lesbar, auch wenn der Host gelöscht wird).</summary>
    public required string HostName { get; set; }

    public RunItemStatus Status { get; set; } = RunItemStatus.Pending;
    public Guid? JobId { get; set; }
    public string? Message { get; set; }

    /// <summary>Was der Plan auf diesem Host bewusst ausgelassen hat (Portainer-Stacks mit Grund); steht am Ende mit in <see cref="Message"/>.</summary>
    public string? Note { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }

    /// <summary>Bis wann sich der Host nach dem Patch zurückmelden muss.</summary>
    public DateTime? VerifyDeadline { get; set; }

    /// <summary>Name des Snapshots vor dem Patch (z. B. "aiop_20261116_0300").</summary>
    public string? SnapshotName { get; set; }

    /// <summary>Laufende Aufgabe beim Hypervisor/Cloud-Anbieter (Proxmox-UPID bzw. Hetzner-Action-ID).</summary>
    public string? PendingTask { get; set; }

    /// <summary>Gesetzt, sobald der Snapshot fertig ist; danach startet der Patch-Job.</summary>
    public DateTime? SnapshotTakenAt { get; set; }
    public DateTime? PrepareDeadline { get; set; }
}

/// <summary>
/// Ereignis, das auf einen Host eines reaktiven Plans zutrifft. Jedes löst genau einmal aus: Der Eintrag bleibt, solange es
/// zutrifft, und merkt sich, dass es behandelt ist. Sonst patchte ein Update, das sich nicht installieren lässt, den Host
/// in Dauerschleife.
/// </summary>
public sealed class RunbookTriggerHit
{
    public long Id { get; set; }
    public Guid RunbookId { get; set; }
    public Runbook? Runbook { get; set; }
    public Guid HostId { get; set; }
    public ManagedHost? Host { get; set; }

    /// <summary>Woran man dasselbe Ereignis wiedererkennt, z. B. "Kev|CVE-2026-1234".</summary>
    public required string Key { get; set; }
    public PlanTriggerKind Kind { get; set; }

    /// <summary>Lesbar, z. B. "CVE-2026-1234 (aktiv ausgenutzt)".</summary>
    public required string Detail { get; set; }

    /// <summary>Betroffener Container (nur Container-Pläne).</summary>
    public string? Container { get; set; }

    public DateTime FirstSeenAt { get; set; }

    /// <summary>Trifft seitdem nicht mehr zu. Nach einer Schonfrist verschwindet der Eintrag, danach zählt es wieder als neu.</summary>
    public DateTime? GoneSince { get; set; }

    /// <summary>Behandelt: Ein Lauf ist dafür gestartet, oder es bestand schon, als der Plan gespeichert wurde.</summary>
    public DateTime? HandledAt { get; set; }

    /// <summary>Der dafür gestartete Lauf; null = bestand schon beim Speichern.</summary>
    public Guid? RunId { get; set; }
}
