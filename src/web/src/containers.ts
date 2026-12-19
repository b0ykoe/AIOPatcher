import type { ContainerItem, ContainerProtection } from "./api";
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

// --- Zeilen der Stack-Listen (Inventar → Stacks, Containers-Reiter) ---------------------------------

/** So lange gilt ein Absturz als aktuell. Was seit Wochen mit Exit 137 steht, hat jemand gestoppt und vergessen: kein Alarm. */
const CRASH_DAYS = 7;

/** Vor Kurzem mit Fehler beendet. */
export const crashed = (c: ContainerItem) => ["exited", "dead"].includes((c.state ?? "").toLowerCase()) && c.exitCode !== 0
  && (!c.finishedAt || Date.now() - new Date(c.finishedAt).getTime() < CRASH_DAYS * 86_400_000);

/** Braucht einen Blick: abgestürzt, ungesund oder startet immer wieder neu. */
export const troubled = (c: ContainerItem) => crashed(c) || c.state === "restarting" || (c.state === "running" && c.health === "unhealthy");

/** Wann ein Container, der nicht läuft, zuletzt lief; null, wenn er läuft oder es nicht bekannt ist. */
export const lastRan = (c: ContainerItem) => (["exited", "dead", "created"].includes((c.state ?? "").toLowerCase()) ? c.finishedAt : null);

export type StackGroup = "active" | "stopped" | "cleanup";

/** Eine Zeile: Compose-Projekt, einzelner Container ohne Compose oder ein Überbleibsel. */
export interface StackRow {
  key: string;
  group: StackGroup;
  /** Compose-Projekt; null = ohne Compose */
  project: string | null;
  title: string;
  /** leer: geschützter Stack, zu dem es gerade keinen Container gibt ("compose down") */
  items: ContainerItem[];
  /** worauf sich der Schutz dieser Zeile bezieht: der ganze Stack oder nur dieser Container */
  scope: "stack" | "container";
}

/**
 * Je Compose-Projekt eine Zeile, ein Container ohne Compose ist eine für sich. Was übrig geblieben ist (cleanup, entscheidet der
 * Server), steht getrennt: das ganze Projekt als eine Zeile, oder der einzelne Container, wenn sein Stack noch lebt.
 */
export function stackRows(containers: ContainerItem[], protection?: ContainerProtection | null): StackRow[] {
  const rows = new Map<string, StackRow>();
  const alive = new Set(containers.filter((c) => !c.cleanup).map(projectOf).filter((p) => p !== null));
  for (const c of containers) {
    const project = projectOf(c);
    const whole = project !== null && !(c.cleanup && alive.has(project));
    const key = `${c.cleanup ? "cleanup" : "stack"}:${whole ? `compose:${project}` : `single:${c.name}`}`;
    const row = rows.get(key);
    if (row) row.items.push(c);
    else rows.set(key, { key, group: c.cleanup ? "cleanup" : "stopped", project, title: whole ? project : c.name, items: [c], scope: whole ? "stack" : "container" });
  }
  for (const row of rows.values()) if (row.group === "stopped" && row.items.some((c) => isRunning(c) || troubled(c))) row.group = "active";

  // Geschützt, aber gerade ganz weg: stehen lassen, sonst ließe sich der Schutz nicht mehr sehen und aufheben
  const projects = new Set(containers.map(projectOf));
  const names = new Set(containers.map((c) => c.name));
  for (const name of protection?.stacks ?? []) {
    if (!projects.has(name)) rows.set(`gone:compose:${name}`, { key: `gone:compose:${name}`, group: "stopped", project: name, title: name, items: [], scope: "stack" });
  }
  for (const name of protection?.containers ?? []) {
    if (!names.has(name)) rows.set(`gone:single:${name}`, { key: `gone:single:${name}`, group: "stopped", project: null, title: name, items: [], scope: "container" });
  }
  return [...rows.values()];
}

/** Was die Zeile schützt; "part" = nur einzelne ihrer Container. */
export const protectedBy = (row: StackRow, protection?: ContainerProtection | null): "host" | "stack" | "container" | "part" | null =>
  protection?.host ? "host"
  : row.items.length === 0 ? row.scope
  : row.items.every((c) => c.protected) ? row.items[0].protected!
  : row.items.some((c) => c.protected) ? "part" : null;

/** Wann die Zeile zuletzt lief (neuester Container); null, wenn etwas läuft oder es nicht bekannt ist. */
export const rowLastRan = (row: StackRow): string | null => (row.items.some(isRunning) ? null : row.items.map(lastRan).filter((x) => x !== null).sort().at(-1) ?? null);

export const stackFilters = ["all", "active", "stopped", "outdated", "cleanup"] as const;
export type StackFilter = (typeof stackFilters)[number];

export const matchesFilter = (row: StackRow, filter: StackFilter) =>
  filter === "all" || (filter === "outdated" ? countUpdates(row.items) > 0 : row.group === filter);

const hit = (text: string | null | undefined, query: string) => !!text && text.toLowerCase().includes(query);

/** Suche über Stack, Container, Image und Compose-Datei. */
export const containerMatches = (c: ContainerItem, query: string) => hit(c.name, query) || hit(c.image, query) || hit(c.compose, query);
export const rowMatches = (row: StackRow, query: string) => query === "" || hit(row.title, query) || row.items.some((c) => containerMatches(c, query) || hit(c.composeFiles, query));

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
