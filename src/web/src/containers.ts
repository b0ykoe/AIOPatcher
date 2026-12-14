import type { ContainerItem } from "./api";
import { t } from "./i18n";

/*
 * Was als Update zählt und was zum Aufräumen ist, entscheidet der Server (ContainerRules): updateAvailable und cleanup.
 * Hier nur zählen und beschriften, damit alle Seiten dieselben Zahlen und Worte zeigen.
 */

/** Läuft er (oder lief er gerade noch)? Gestoppte bekommen bei einem Update das neue Image, bleiben aber aus. */
export const isRunning = (c: Pick<ContainerItem, "state">) => ["running", "restarting", "paused"].includes((c.state ?? "").toLowerCase());

export const projectOf = (c: Pick<ContainerItem, "compose">) => c.compose?.split("/")[0] ?? null;

/** Container-Updates: Container mit einspielbarem neuem Image, dazu je App mit eigenem Update-Skript eins, wenn es eine neue Version gibt. */
export function countUpdates(containers: ContainerItem[]): number {
  const apps = new Set(containers.filter((c) => c.recipe?.available).map((c) => `${c.recipe!.id}|${projectOf(c)}`));
  return containers.filter((c) => c.updateAvailable).length + apps.size;
}

const blockers = ["portainer", "noFile", "noService", "backup", "agent", "recipe", "self", "autoRemove", "pinned", "dependents", "partnerGone", "noEngine"] as const;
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
