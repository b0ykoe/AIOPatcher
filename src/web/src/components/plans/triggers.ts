import {
  IconAlertOctagon, IconBrandDocker, IconBug, IconCalendarX, IconFlame, IconHeartBroken, IconHourglassHigh, IconPackage, IconRefresh, IconShieldCheck,
  IconScript, IconSkull, IconStack2,
} from "@tabler/icons-react";
import type { PlanTarget, PlanTrigger, PlanTriggerKind } from "../../api";
import { t } from "../../i18n";

/** Auslöser eines reaktiven Plans, wie ihn der Editor zeigt. Grenzen wie ReactivePlans.Range im Server. */
export interface TriggerDef {
  kind: PlanTriggerKind;
  icon: typeof IconBug;
  targets: PlanTarget[];
  /** Schwelle; fehlt = der Auslöser hat keine */
  value?: { min: number; max: number; step: number; preset: number; decimals?: number; suffix?: "percent" | "days" };
  /** Paketmuster statt Zahl */
  pattern?: boolean;
  /** stützt sich auf den CVE-Abgleich */
  cve?: boolean;
}

const both: PlanTarget[] = ["System", "Containers"];

export const triggerDefs: TriggerDef[] = [
  { kind: "NewImage", icon: IconBrandDocker, targets: ["Containers"] },
  { kind: "AppVersion", icon: IconScript, targets: ["Containers"] },
  { kind: "ContainerUnhealthy", icon: IconHeartBroken, targets: ["Containers"] },
  { kind: "Kev", icon: IconFlame, targets: both, cve: true },
  { kind: "Ransomware", icon: IconSkull, targets: both, cve: true },
  { kind: "Cvss", icon: IconAlertOctagon, targets: both, cve: true, value: { min: 0.1, max: 10, step: 0.5, preset: 9, decimals: 1 } },
  { kind: "Epss", icon: IconBug, targets: both, cve: true, value: { min: 1, max: 100, step: 5, preset: 50, suffix: "percent" } },
  { kind: "SecurityUpdate", icon: IconShieldCheck, targets: ["System"] },
  { kind: "Package", icon: IconPackage, targets: ["System"], pattern: true },
  { kind: "SecurityCount", icon: IconStack2, targets: ["System"], value: { min: 1, max: 500, step: 1, preset: 10 } },
  { kind: "UpdateAge", icon: IconHourglassHigh, targets: ["System"], value: { min: 1, max: 365, step: 1, preset: 30, suffix: "days" } },
  { kind: "RebootRequired", icon: IconRefresh, targets: ["System"] },
  { kind: "MissedWindow", icon: IconCalendarX, targets: both },
];

export const triggersFor = (target: PlanTarget) => triggerDefs.filter((d) => d.targets.includes(target));

/** "aktiv ausgenutzt", "CVSS ab 9", "Paket openssh*" */
export const describeTrigger = (x: PlanTrigger) =>
  t(`plans.trigger.${x.kind}.short`, { value: x.value ?? "", pattern: (x.pattern ?? "").split(",").map((p) => p.trim()).filter(Boolean).join(", ") });

/** Fehlt noch eine Angabe (leere Zahl, kein Muster), lehnt der Server ab; die Vorschau wartet dann. */
export const isComplete = (x: PlanTrigger) => {
  const def = triggerDefs.find((d) => d.kind === x.kind);
  return !!def && (!def.value || typeof x.value === "number") && (!def.pattern || !!x.pattern?.trim());
};
