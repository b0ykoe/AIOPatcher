import type { ContainerItem } from "./api";
import { t } from "./i18n";

/*
 * Was als Update zählt und was zum Aufräumen ist, entscheidet der Server (ContainerRules): updateAvailable, portainer und cleanup.
 * Hier nur zählen und beschriften, damit alle Seiten dieselben Zahlen und Worte zeigen.
 */

/** Läuft er (oder lief er gerade noch)? Gestoppte bekommen bei einem Update das neue Image, bleiben aber aus. */
export const isRunning = (c: Pick<ContainerItem, "state">) => ["running", "restarting", "paused"].includes((c.state ?? "").toLowerCase());

export const projectOf = (c: Pick<ContainerItem, "compose">) => c.compose?.split("/")[0] ?? null;

/** Neues Image, das über Portainer kommt: nicht einzeln, sondern mit dem ganzen Stack. */
export const isStackUpdate = (c: Pick<ContainerItem, "newImage" | "portainer">) => !!c.newImage && !!c.portainer && !c.portainer.blocker;

/** Neues Image, das sich von hier aus einspielen lässt: durch den Agent oder über Portainer. */
export const isUpdate = (c: Pick<ContainerItem, "updateAvailable" | "newImage" | "portainer">) => c.updateAvailable || isStackUpdate(c);

/** Warum sich ein neues Image hier nicht einspielen lässt; null = es geht. */
export const blockerOf = (c: Pick<ContainerItem, "updateBlocker" | "portainer">) => (c.portainer ? c.portainer.blocker : c.updateBlocker);

/** Container-Updates: Container mit einspielbarem neuem Image, dazu je App mit eigenem Update-Skript eins, wenn es eine neue Version gibt. */
export function countUpdates(containers: ContainerItem[]): number {
  const apps = new Set(containers.filter((c) => c.recipe?.available).map((c) => `${c.recipe!.id}|${projectOf(c)}`));
  return containers.filter(isUpdate).length + apps.size;
}

/** Job, mit dem das letzte Update dieses Stacks gescheitert ist; null = nicht gescheitert. */
export const failedUpdateOf = (stack: Pick<ContainerItem, "failedUpdateJob">[]) => stack.find((c) => c.failedUpdateJob)?.failedUpdateJob ?? null;

const blockers = ["portainer", "portainerOff", "portainerOffline", "stackStopped", "stackSelf", "noFile", "noService", "backup", "agent", "recipe", "self", "autoRemove", "pinned", "dependents", "partnerGone", "noEngine"] as const;
type Blocker = (typeof blockers)[number];
const known = (blocker: string): blocker is Blocker => (blockers as readonly string[]).includes(blocker);

/** Werkzeug, das den Container verwaltet ("managed:Kubernetes"), sonst null. */
const tool = (blocker: string) => (blocker.startsWith("managed:") ? blocker.slice("managed:".length) : null);

/** Ein, zwei Worte, warum ein neues Image hier nicht eingespielt wird bzw. warum der Container weg kann. */
export const blockerShort = (blocker: string): string =>
  tool(blocker) ?? (known(blocker) ? t(`containers.blockerShort.${blocker}`) : t("containers.blockerShort.other"));

/** Dasselbe als Satz, mit dem Weg, der stattdessen hilft. */
export const blockerLong = (blocker: string, service = "", files = "Compose"): string => {
  const managed = tool(blocker);
  return managed ? t("containers.blocker.managed", { tool: managed })
    : known(blocker) && blocker !== "recipe" ? t(`containers.blocker.${blocker}`, { service, files })
    : t("containers.blocker.other");
};
