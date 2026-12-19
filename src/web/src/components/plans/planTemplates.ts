import type { FailurePolicy, HostSummary, PatchScope, PlanTarget, PlanTrigger } from "../../api";
import { t } from "../../i18n";

/** Entwurf einer Gruppe im Plan-Editor (entspricht WaveRequest der API). */
export interface GroupDraft {
  key: string;
  name: string;
  scope: PatchScope;
  allowReboot: boolean;
  removeOldKernels: boolean;
  requireApproval: boolean;
  snapshotBeforePatch: boolean;
  requireBackupWithinHours: number | null;
  pauseAfterMinutes: number | null;
  hostIds: string[];
  memberTags: string;
  memberSiteId: string | null;
  includeOthers: boolean;
  /** Container-Plan: Muster, kommagetrennt */
  containerInclude: string;
  containerExclude: string;
  /** auch Apps mit eigenem Update-Skript (z. B. mailcow) */
  runAppScripts: boolean;
  /** auch Portainer-Stacks (immer der ganze Stack) */
  includePortainerStacks: boolean;
}

export interface PlanDraft {
  name: string;
  description: string;
  failurePolicy: FailurePolicy;
  scheduleEnabled: boolean;
  scheduleDays: number;
  scheduleStart: string;
  scheduleDurationMinutes: number;
  groups: GroupDraft[];
  target: PlanTarget;
  /** startet bei Ereignissen; der Zeitplan ist dann das Fenster, in dem er darf (aus = jederzeit) */
  reactive: boolean;
  triggersEnabled: boolean;
  triggers: PlanTrigger[];
  triggerDelayHours: number;
  triggerCooldownHours: number;
  ignoreFreezes: boolean;
  /** beim Speichern auch für das starten, was jetzt schon zutrifft */
  triggerExisting: boolean;
}

export type TemplateKey = "homelab" | "security" | "testFirst" | "proxmox" | "hypervisor" | "containers"
  | "emergency" | "critical" | "exposed" | "catchUp" | "nightReboot" | "newImages" | "containerEmergency";

/** Vorlagen, die bei Ereignissen starten */
export const reactiveTemplates: TemplateKey[] = ["emergency", "critical", "exposed", "catchUp", "nightReboot", "newImages", "containerEmergency"];
const containerTemplates: TemplateKey[] = ["containers", "newImages", "containerEmergency"];
export const isReactiveTemplate = (key: TemplateKey) => reactiveTemplates.includes(key);
export const templateTarget = (key: TemplateKey): PlanTarget => (containerTemplates.includes(key) ? "Containers" : "System");

/** Datenbanken nicht nebenbei aktualisieren: Ein neues Major-Image braucht oft eine Migration von Hand. */
const DATABASES = "*postgres*,*mariadb*,*mysql*,*mongo*";

const SUNDAY = 64;
const DAILY = 127;

let counter = 0;
export const newKey = () => `g${Date.now()}${counter++}`;

export function emptyGroup(name: string, overrides: Partial<GroupDraft> = {}): GroupDraft {
  return {
    key: newKey(), name, scope: "Security", allowReboot: false, removeOldKernels: false, requireApproval: false, snapshotBeforePatch: false,
    requireBackupWithinHours: null, pauseAfterMinutes: null, hostIds: [], memberTags: "", memberSiteId: null, includeOthers: false,
    containerInclude: "", containerExclude: "", runAppScripts: false, includePortainerStacks: true, ...overrides,
  };
}

export function emptyPlan(): PlanDraft {
  return {
    name: "", description: "", failurePolicy: "ContinueAndReport", scheduleEnabled: true, scheduleDays: SUNDAY, scheduleStart: "03:00",
    scheduleDurationMinutes: 240, groups: [emptyGroup(t("plans.groupAll"), { includeOthers: true })],
    target: "System", reactive: false, triggersEnabled: false, triggers: [], triggerDelayHours: 0, triggerCooldownHours: 12, ignoreFreezes: false, triggerExisting: false,
  };
}

/** Reaktiver Plan: jederzeit, alle Hosts. Neben dem normalen Patch-Plan, daher darf er immer "alle übrigen" haben. */
function reactivePlan(key: TemplateKey, triggers: PlanTrigger[], group: Partial<GroupDraft>, plan: Partial<PlanDraft> = {}): PlanDraft {
  return {
    ...emptyPlan(), name: t(`plans.tpl.${key}.name`), description: t(`plans.tpl.${key}.text`), target: templateTarget(key),
    reactive: true, triggersEnabled: true, triggers, scheduleEnabled: false, scheduleDays: DAILY,
    groups: [emptyGroup(templateTarget(key) === "Containers" ? t("plans.groupDocker") : t("plans.groupAll"), { includeOthers: true, ...group })], ...plan,
  };
}

export const isProxmoxHost = (h: HostSummary) => (h.osName ?? "").toLowerCase().includes("proxmox");

/**
 * Vorlage → fertiger Entwurf. "Alle Hosts" heißt: Gruppe mit "alle übrigen" (neue Hosts kommen automatisch dazu); hat
 * schon ein anderer Plan derselben Art "alle übrigen" (othersTaken), nimmt die Vorlage stattdessen die Hosts, die noch in
 * keinem Plan sind.
 */
export function fromTemplate(key: TemplateKey, hosts: HostSummary[], othersTaken: boolean): PlanDraft {
  const unplanned = hosts.filter((h) => !h.planId && h.status !== "Revoked").map((h) => h.id);
  const everyone = (name: string, extra: Partial<GroupDraft>) =>
    emptyGroup(name, othersTaken ? { hostIds: unplanned, ...extra } : { includeOthers: true, ...extra });

  switch (key) {
    case "homelab":
      return {
        ...emptyPlan(), name: t("plans.tpl.homelab.name"), description: t("plans.tpl.homelab.text"),
        scheduleDays: SUNDAY, scheduleStart: "03:00", scheduleDurationMinutes: 240,
        groups: [everyone(t("plans.groupAll"), { scope: "All", allowReboot: true })],
      };
    case "security":
      return {
        ...emptyPlan(), name: t("plans.tpl.security.name"), description: t("plans.tpl.security.text"),
        scheduleDays: DAILY, scheduleStart: "02:00", scheduleDurationMinutes: 120,
        groups: [everyone(t("plans.groupAll"), { scope: "Security", allowReboot: false })],
      };
    case "testFirst":
      return {
        ...emptyPlan(), name: t("plans.tpl.testFirst.name"), description: t("plans.tpl.testFirst.text"),
        scheduleDays: SUNDAY, scheduleStart: "02:00", scheduleDurationMinutes: 300,
        groups: [
          emptyGroup(t("plans.groupTest"), { scope: "All", allowReboot: true, memberTags: "test", pauseAfterMinutes: 60 }),
          everyone(t("plans.groupRest"), { scope: "All", allowReboot: true }),
        ],
      };
    case "proxmox": {
      const nodes = hosts.filter((h) => isProxmoxHost(h) && h.status !== "Revoked").map((h) => h.id);
      const guests = hosts.filter((h) => !isProxmoxHost(h) && h.mapped && h.status !== "Revoked").map((h) => h.id);
      return {
        ...emptyPlan(), name: t("plans.tpl.proxmox.name"), description: t("plans.tpl.proxmox.text"),
        scheduleDays: SUNDAY, scheduleStart: "02:00", scheduleDurationMinutes: 360,
        groups: [
          emptyGroup(t("plans.groupGuests"), { scope: "All", allowReboot: true, snapshotBeforePatch: true, requireBackupWithinHours: 48, hostIds: guests }),
          emptyGroup(t("plans.groupHypervisor"), { scope: "All", allowReboot: true, requireApproval: true, hostIds: nodes }),
        ],
      };
    }
    case "hypervisor": {
      // Nur die Proxmox-Hosts selbst: anzeigen, und installiert wird erst nach deiner Freigabe (auch ausgenommene)
      const nodes = hosts.filter((h) => isProxmoxHost(h) && h.status !== "Revoked").map((h) => h.id);
      return {
        ...emptyPlan(), name: t("plans.tpl.hypervisor.name"), description: t("plans.tpl.hypervisor.text"),
        scheduleDays: SUNDAY, scheduleStart: "04:00", scheduleDurationMinutes: 240,
        groups: [emptyGroup(t("plans.groupHypervisor"), { scope: "All", allowReboot: false, requireApproval: true, hostIds: nodes })],
      };
    }
    case "containers":
      return {
        ...emptyPlan(), name: t("plans.tpl.containers.name"), description: t("plans.tpl.containers.text"), target: "Containers",
        scheduleDays: SUNDAY, scheduleStart: "05:00", scheduleDurationMinutes: 120,
        // Hosts ohne Container kennt diese Seite nicht: ohne "alle übrigen" wählt man sie im Editor selbst
        groups: [emptyGroup(t("plans.groupDocker"), { includeOthers: !othersTaken, containerExclude: DATABASES })],
      };
    case "emergency":
      return reactivePlan(key, [{ kind: "Kev" }], { scope: "Security" }, { ignoreFreezes: true });
    case "critical":
      return reactivePlan(key, [{ kind: "Cvss", value: 9 }, { kind: "Kev" }, { kind: "Epss", value: 50 }], { scope: "Security", allowReboot: true },
        { scheduleEnabled: true, scheduleStart: "02:00", scheduleDurationMinutes: 180 });
    case "exposed":
      return reactivePlan(key, [{ kind: "SecurityUpdate" }], { name: t("plans.groupExposed"), scope: "Security", includeOthers: false, memberTags: "public" });
    case "catchUp":
      return reactivePlan(key, [{ kind: "MissedWindow" }, { kind: "UpdateAge", value: 30 }], { scope: "Security" });
    case "nightReboot":
      return reactivePlan(key, [{ kind: "RebootRequired" }], { scope: "Security", allowReboot: true },
        { scheduleEnabled: true, scheduleStart: "03:00", scheduleDurationMinutes: 120 });
    case "newImages":
      return reactivePlan(key, [{ kind: "NewImage" }], { containerExclude: DATABASES },
        { scheduleEnabled: true, scheduleStart: "04:00", scheduleDurationMinutes: 120, triggerDelayHours: 24 });
    case "containerEmergency":
      return reactivePlan(key, [{ kind: "Kev" }, { kind: "Epss", value: 50 }, { kind: "ContainerUnhealthy" }], {}, { ignoreFreezes: true });
  }
}

/** Entwurf → Anfrage an POST/PUT /api/runbooks. */
export function draftToRequest(draft: PlanDraft) {
  return {
    name: draft.name, description: draft.description || null, failurePolicy: draft.failurePolicy,
    scheduleEnabled: draft.scheduleEnabled, scheduleDays: draft.scheduleDays, scheduleStart: draft.scheduleStart,
    scheduleDurationMinutes: draft.scheduleDurationMinutes,
    target: draft.target, reactive: draft.reactive, triggersEnabled: draft.triggersEnabled, triggers: draft.reactive ? draft.triggers : [],
    triggerDelayHours: draft.triggerDelayHours, triggerCooldownHours: draft.triggerCooldownHours, ignoreFreezes: draft.ignoreFreezes,
    triggerExisting: draft.triggerExisting,
    waves: draft.groups.map((g) => ({
      name: g.name, scope: g.scope, allowReboot: g.allowReboot, removeOldKernels: g.removeOldKernels, requireApproval: g.requireApproval, hostIds: g.hostIds,
      snapshotBeforePatch: g.snapshotBeforePatch, requireBackupWithinHours: g.requireBackupWithinHours, pauseAfterMinutes: g.pauseAfterMinutes,
      memberTags: g.memberTags || null, memberSiteId: g.memberSiteId, includeOthers: g.includeOthers,
      containerInclude: g.containerInclude || null, containerExclude: g.containerExclude || null, runAppScripts: g.runAppScripts,
      includePortainerStacks: g.includePortainerStacks,
    })),
  };
}
