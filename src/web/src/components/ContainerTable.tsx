import { Fragment, useState, type ReactNode } from "react";
import { Link, useNavigate } from "react-router";
import {
  ActionIcon, Affix, Anchor, Badge, Box, Button, Card, Checkbox, Group, Menu, Paper, SegmentedControl, Select, Stack, Table, Text, TextInput, Tooltip, Transition, UnstyledButton,
} from "@mantine/core";
import { useMediaQuery } from "@mantine/hooks";
import {
  IconArrowDown, IconBox, IconCheckbox, IconChevronDown, IconChevronRight, IconDownload, IconHammer, IconInfoCircle, IconPlayerPlay, IconPlayerStop, IconRefresh,
  IconRotateClockwise, IconScript, IconSearch, IconServer, IconShieldLock, IconShieldOff, IconStack2, IconTrash, IconX,
} from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatRelative, type ContainerItem, type ContainerManagement, type ContainerRecipe } from "../api";
import { useCan } from "../App";
import {
  blockerLong, blockerOf, blockerShort, containerMatches, countUpdates, crashed, failedUpdateOf, isRunning, isStackUpdate, isUpdate, lastRan, matchesFilter, projectOf, protectedBy,
  rowLastRan, rowMatches, stackFilters, stackRows, troubled, type StackFilter, type StackGroup, type StackRow,
} from "../containers";
import { FeatureOffHint, useFeatures } from "../features";
import { confirmAction, notifyError, notifySuccess } from "./ui";
import { ContainerVulnModal, cveRank, RegistryCell, registryRank, StateCell, stateRank, VulnCell, vulnTone } from "./ContainerCells";
import { protectTarget, useContainerManager } from "./ContainerManager";
import { RecipeState } from "./RecipeState";
import { confirmStackUpdate } from "./stackUpdate";
import { KevBadge } from "./UpdateBadges";

type SortKey = "name" | "state" | "registry" | "cves";

const best = (row: StackRow, rank: (c: ContainerItem) => number) => Math.min(99, ...row.items.map(rank));
const byName = (a: StackRow, b: StackRow) => a.title.localeCompare(b.title);
/** Gestoppte: zuletzt gelaufene zuerst, was nie lief oder gar keinen Container hat, am Ende. */
const byLastRun = (a: StackRow, b: StackRow) => (rowLastRan(b) ?? "").localeCompare(rowLastRan(a) ?? "");

const compare: Record<SortKey, (a: StackRow, b: StackRow) => number> = {
  name: byName,
  state: (a, b) => a.group === "active" ? best(a, stateRank) - best(b, stateRank) || best(a, registryRank) - best(b, registryRank) : byLastRun(a, b),
  registry: (a, b) => best(a, registryRank) - best(b, registryRank),
  cves: (a, b) => best(a, cveRank) - best(b, cveRank),
};

const groups = ["active", "stopped", "cleanup"] as const satisfies StackGroup[];
const ALL = "__all";
const STACK = "__stack:";
const NOTHING: ReadonlySet<string> = new Set();
const DAY = 86_400_000;

const affectedBy = (c: ContainerItem) => c.vulns?.state === "ok" && c.vulns.count > 0;
/** Aktiv ausgenutzt, laut Debian aber nicht relevant: zählt nicht, wird trotzdem immer genannt. */
const quietKev = (c: ContainerItem) => (c.vulns?.kevNotRelevant ?? 0) > 0;
/** Auf dem Handy steht "keine" nur, wo dahinter doch etwas liegt (akzeptiert, nicht relevant): Ein Tipp öffnet die Liste. */
const hasVulnInfo = (c: ContainerItem) => affectedBy(c) || (c.vulns?.state === "ok" && (c.vulns.accepted ?? 0) + (c.vulns.notRelevant ?? 0) > 0);
const serviceOf = (c: ContainerItem) => c.compose?.split("/").slice(1).join("/") || null;
const subtle = "1px solid var(--mantine-color-default-border)";

/** Suche und Filter über den Listen; die Zahlen kommen aus denselben Zeilen, die darunter stehen. */
export function StackFilterBar({ count, filter, onFilter, query, onQuery }: {
  count: Record<StackFilter, number>; filter: StackFilter; onFilter: (filter: StackFilter) => void; query: string; onQuery: (query: string) => void;
}) {
  const { t } = useTranslation();
  // Was es gerade nicht gibt, braucht keinen Knopf
  const data = stackFilters.filter((f) => f === "all" || f === filter || count[f] > 0).map((f) => ({ value: f, label: `${t(`stacks.filter_${f}`)} (${count[f]})` }));
  return (
    <Group justify="space-between" gap="xs" wrap="wrap">
      <TextInput size="xs" placeholder={t("stacks.search")} aria-label={t("stacks.search")} leftSection={<IconSearch size={14} />} value={query}
        onChange={(e) => onQuery(e.currentTarget.value)} style={{ flex: "1 1 220px" }} maw={{ base: "100%", sm: 320 }} />
      <SegmentedControl size="xs" visibleFrom="sm" value={filter} onChange={(v) => onFilter(v as StackFilter)} data={data} />
      <Select size="xs" hiddenFrom="sm" style={{ flex: "1 1 140px" }} aria-label={t("stacks.filter")} allowDeselect={false} value={filter}
        onChange={(v) => v && onFilter(v as StackFilter)} data={data} />
    </Group>
  );
}

export const countFilters = (rows: StackRow[]): Record<StackFilter, number> =>
  Object.fromEntries(stackFilters.map((f) => [f, rows.filter((r) => matchesFilter(r, f)).length])) as Record<StackFilter, number>;

/** Auf einen Blick: erst, was zu tun ist, dann der Rest (Kopf der Liste und Kacheln der Server). */
export function StackSummary({ containers, size = "sm" }: { containers: ContainerItem[]; size?: "xs" | "sm" }) {
  const { t } = useTranslation();
  const live = containers.filter((c) => !c.cleanup);
  const updates = countUpdates(containers);
  const cleanup = containers.length - live.length;
  const failed = new Set(containers.map((c) => c.failedUpdateJob && (projectOf(c) ?? c.name)).filter(Boolean)).size;
  const badges = [
    { color: "red", label: t("containers.sumTrouble", { count: live.filter(troubled).length }), show: live.some(troubled) },
    { color: "red", label: t("containers.sumFailed", { count: failed }), show: failed > 0 },
    { color: "blue", label: t("containers.sumUpdates", { count: updates }), show: updates > 0 },
    { color: "teal", label: t("containers.sumCurrent"), show: updates === 0 && live.some((c) => c.checkedAt) },
    { color: "teal", label: t("containers.sumRunning", { count: live.filter(isRunning).length }), show: live.some(isRunning) },
    { color: "gray", label: t("containers.sumStopped", { count: live.filter((c) => !isRunning(c)).length }), show: live.some((c) => !isRunning(c)) },
    { color: "gray", label: t("containers.sumCleanup", { count: cleanup }), show: cleanup > 0 },
  ];
  return <>{badges.filter((b) => b.show).map((b) => <Badge key={b.label} size={size} color={b.color}>{b.label}</Badge>)}</>;
}

/**
 * Stacks und Container eines Servers als eine kompakte Liste (wie Portainer, nur kleiner): je Compose-Projekt oder einzelnem
 * Container eine Zeile, die Container eines Stacks klappen darunter auf. Drei Gruppen: aktiv, gestoppt, aufräumen. Mit den
 * Kästchen wählt man mehrere Zeilen, die Leiste unten wirkt auf die Auswahl (starten, stoppen, aktualisieren, schützen, löschen).
 * Im Containers-Reiter eines Hosts sind die Container gleich aufgeklappt, im Inventar erst auf Klick.
 */
export function ContainerTable({ containers, hostId, onRechecked, host, management, view, selection, onSelection }: {
  containers: ContainerItem[]; hostId?: string; onRechecked?: () => void;
  /** Inventar → Stacks: Server als Überschrift (Link auf seinen Containers-Reiter). */
  host?: { name: string; siteName: string | null };
  /** Mini-Docker-Manager: was Agent und lokale Policy des Hosts erlauben, und was geschützt ist */
  management?: ContainerManagement | null;
  /** Filter und Suche der Seite; ohne stehen sie über der Liste */
  view?: { filter: StackFilter; query: string };
  /** Auswahl der Seite (nur ein Server zur Zeit, jeder Job läuft auf einem); ohne verwaltet die Liste sie selbst */
  selection?: ReadonlySet<string>;
  onSelection?: (keys: ReadonlySet<string>) => void;
}) {
  const { t } = useTranslation();
  const can = useCan();
  const navigate = useNavigate();
  const { isOn } = useFeatures();
  const canUpdate = !!hostId && can.operate && isOn("AppUpdates");
  const manager = useContainerManager(hostId, management, onRechecked);
  const protection = management?.protection;
  const selectable = manager.active || manager.canProtect;
  const actionColumn = canUpdate || selectable;
  const showCves = containers.some((c) => c.vulns && c.vulns.state !== "off");
  // Auf schmaleren Bildschirmen steht das Image unter dem Namen statt in einer eigenen Spalte
  const wide = useMediaQuery("(min-width: 1500px)", true, { getInitialValueInEffect: false });
  const columns = (wide ? 4 : 3) + (selectable ? 1 : 0) + (showCves ? 1 : 0) + (actionColumn ? 1 : 0);
  const [busy, setBusy] = useState(false);
  const [vulnsOf, setVulnsOf] = useState<string | null>(null);
  const [updating, setUpdating] = useState<string | null>(null);
  const [sort, setSort] = useState<SortKey>("state");
  const [toggled, setToggled] = useState<ReadonlySet<string>>(NOTHING);
  const [ownFilter, setOwnFilter] = useState<StackFilter>("all");
  const [ownQuery, setOwnQuery] = useState("");
  const [ownSelection, setOwnSelection] = useState<ReadonlySet<string>>(NOTHING);
  const selected = selection ?? ownSelection;
  const select = onSelection ?? setOwnSelection;
  const filter = view?.filter ?? ownFilter;
  const query = (view?.query ?? ownQuery).trim().toLowerCase();
  const seen = containers.map((c) => c.seenAt).filter((x): x is string => !!x).sort().at(-1) ?? null;
  const checked = containers.map((c) => c.checkedAt).filter((x): x is string => !!x).sort().at(0) ?? null;

  const all = stackRows(containers, protection);
  const found = all.filter((r) => rowMatches(r, query));
  const rows = found.filter((r) => matchesFilter(r, filter)).sort((a, b) => compare[sort](a, b) || byName(a, b));
  // Nur, was man sieht, ist ausgewählt: Ein Filter darf nichts Verstecktes mitlöschen
  const chosen = rows.filter((r) => selected.has(r.key));
  const picked = chosen.flatMap((r) => r.items);

  // Neu prüfen: Registry sofort, der Agent meldet seine Container beim nächsten Abruf (Sekunden bis wenige Minuten)
  const recheck = async () => {
    if (!hostId) return;
    setBusy(true);
    try {
      await api.post(`/api/hosts/${hostId}/containers/recheck`);
      notifySuccess(t("security.recheckStarted"));
      onRechecked?.();
    } catch (e) {
      notifyError(e);
    } finally {
      setBusy(false);
    }
  };

  /** Job anlegen und zum Live-Log wechseln. */
  const startJob = async (key: string, path: string, body: unknown, started: (job: { id: string; containers?: string[] }) => string) => {
    setUpdating(key);
    try {
      const job = await api.post<{ id: string; containers?: string[] }>(`/api/hosts/${hostId}/containers/${path}`, body);
      notifySuccess(started(job));
      navigate(`/jobs/${job.id}`);
    } catch (e) {
      notifyError(e);
    } finally {
      setUpdating(null);
    }
  };

  // Ein Container: Image ziehen bzw. neu bauen, nur diesen Dienst neu erstellen bzw. ohne Compose neu anlegen (Job mit Log)
  const update = (c: ContainerItem) =>
    confirmAction({
      title: c.baseImage ? t("containers.rebuildTitle", { name: c.name }) : t("containers.updateTitle", { name: c.name }),
      message: (
        <>
          {c.baseImage
            ? t("containers.rebuildText", { image: c.baseImage, compose: c.compose ?? "" })
            : c.compose ? t("containers.updateText", { image: c.image, compose: c.compose }) : t("containers.updateSingleText", { image: c.image })}
          {!isRunning(c) && <><br /><br />{t("containers.updateStoppedNote")}{lastRan(c) && ` (${t("containers.lastRan", { when: formatRelative(lastRan(c)) })})`}</>}
        </>
      ),
      confirmLabel: c.baseImage ? t("containers.rebuild") : t("containers.update"),
      onConfirm: () => startJob(c.name, `${encodeURIComponent(c.name)}/update`, undefined, () => t("containers.updateStarted", { name: c.name })),
    });

  // App mit eigenem Update-Skript (Update-Rezept, z. B. mailcow): ein Ablauf für das ganze Compose-Projekt
  const updateViaRecipe = (recipe: ContainerRecipe, c: ContainerItem) =>
    confirmAction({
      title: t("containers.recipeTitle", { app: recipe.app }),
      message: (
        <>
          {t("containers.recipeText", { name: recipe.name, project: projectOf(c) ?? c.name })}
          {recipe.note && <><br /><br />{recipe.note}</>}
          {recipe.docs && <><br /><br /><Anchor href={recipe.docs} target="_blank" rel="noreferrer" size="sm">{t("containers.recipeDocs")}</Anchor></>}
        </>
      ),
      confirmLabel: t("containers.recipeUpdate", { name: recipe.name }),
      onConfirm: () => startJob(`${STACK}${projectOf(c)}`, `${encodeURIComponent(c.name)}/update`, undefined, () => t("containers.recipeStarted", { name: recipe.name })),
    });

  // Alle mit neuem Image, die eines Stacks oder nur die ausgewählten, in einem Job; der Agent bündelt je Compose-Projekt. Gestoppte bleiben gestoppt.
  const updateMany = (project: string | null, only?: ContainerItem[]) => {
    const scope = only ?? (project === null ? containers : containers.filter((c) => projectOf(c) === project));
    const viaPortainer = scope.find(isStackUpdate)?.portainer;
    if (project !== null && viaPortainer) {
      confirmStackUpdate({
        integrationId: viaPortainer.integrationId, stackId: viaPortainer.stackId, name: viaPortainer.stack, git: viaPortainer.git, gitRef: viaPortainer.gitRef,
        count: viaPortainer.containers, stopped: scope.filter((c) => c.portainer && !isRunning(c)).map((c) => c.name),
      }, (started) => {
        onRechecked?.();
        if (started && !host) navigate("/inventory?tab=stacks"); // dort stehen Verlauf und Protokoll
      });
      return;
    }

    const todo = scope.filter((c) => c.updateAvailable);
    const single = todo.filter((c) => !c.compose);
    // Neues Image, aber nicht von hier aus; Apps mit Update-Skript nur, wenn es auch eine neue Version gibt (einmal je App)
    const skipped = scope.filter((c) => c.newImage && blockerOf(c) && !c.cleanup && !c.recipe).map((c) => `${c.name} (${blockerShort(blockerOf(c)!)})`)
      .concat([...new Set(scope.filter((c) => c.recipe?.available).map((c) => `${c.recipe!.app} (${blockerShort("recipe")})`))]);
    const portainerStacks = [...new Set(scope.filter(isStackUpdate).map((c) => c.portainer!.stack))];
    const stopped = todo.filter((c) => !isRunning(c));
    const names = (list: ContainerItem[]) => list.map((c) => c.name).join(", ");
    confirmAction({
      title: project === null ? t("containers.updateAllTitle", { count: todo.length }) : t("containers.updateStackTitle", { project }),
      message: (
        <>
          {t("containers.updateAllText")}
          <br /><br />
          <b>{t("containers.updateAllList")}</b> {names(todo)}
          {stopped.length > 0 && <><br /><b>{t("containers.updateAllStopped")}</b> {stopped
            .map((c) => (lastRan(c) ? `${c.name} (${t("containers.lastRan", { when: formatRelative(lastRan(c)) })})` : c.name)).join(", ")}</>}
          {skipped.length > 0 && (
            <><br /><b>{t("containers.updateAllSkipped")}</b> {skipped.join(", ")}</>
          )}
          {portainerStacks.length > 0 && <><br /><br />{t("containers.updateAllPortainer", { names: portainerStacks.join(", ") })}</>}
          {single.length > 0 && <><br /><br />{t("containers.updateAllSingle", { names: names(single) })}</>}
        </>
      ),
      confirmLabel: only ? t("containers.update") : project === null ? t("containers.updateAll", { count: todo.length }) : t("containers.updateStack"),
      onConfirm: () => startJob(project === null ? ALL : `${STACK}${project}`, "update-all", { project, containers: only?.map((c) => c.name) },
        (job) => t("containers.updateAllStarted", { count: job.containers?.length ?? todo.length })),
    });
  };
  const updatableCount = containers.filter((c) => c.updateAvailable).length;

  // --- Aufklappen und Auswählen ------------------------------------------------------------------------

  const opens = (row: StackRow) => row.items.length > 1 || row.items.some((c) => c.recipe);
  /** Auf der Host-Seite ab Werk offen, im Inventar zu; trifft die Suche einen Container darin, klappt die Zeile auf. */
  const isOpen = (row: StackRow) => opens(row) && (toggled.has(row.key) !== !host || (query !== "" && row.items.some((c) => containerMatches(c, query)) && !row.title.toLowerCase().includes(query)));
  const flip = (set: ReadonlySet<string>, keys: string[], on?: boolean) => {
    const next = new Set(set);
    for (const key of keys) if (on ?? !next.has(key)) next.add(key); else next.delete(key);
    return next;
  };
  const toggleOpen = (row: StackRow) => setToggled(flip(toggled, [row.key]));
  /** Was "alle auswählen" und die Schnellauswahl zum Löschen anbieten: steht, ungeschützt. Laufendes und Geschütztes nur einzeln. */
  const pickable = (row: StackRow) => row.items.length > 0 && !row.items.some(isRunning) && protectedBy(row, protection) === null;
  const olderThan = (days: number) => (row: StackRow) => pickable(row) && rowLastRan(row) !== null && Date.now() - new Date(rowLastRan(row)!).getTime() > days * DAY;

  // --- Zellen -------------------------------------------------------------------------------------------

  const blockerHint = (c: ContainerItem, blocker: string) => blockerLong(blocker, serviceOf(c) ?? "", c.composeFiles?.split(",").join(", ") || "Compose");
  const note = (label: string, hint: string) => (
    <Tooltip label={hint} multiline w={300}>
      <Group gap={4} wrap="nowrap" c="dimmed" style={{ cursor: "help", minWidth: 0 }}>
        <IconInfoCircle size={14} style={{ flexShrink: 0 }} />
        <Text size="xs" truncate>{label}</Text>
      </Group>
    </Tooltip>
  );
  /** Update-Knopf eines Containers; lässt sich ein neues Image hier nicht (einzeln) einspielen, steht dort, warum. */
  const action = (c: ContainerItem): ReactNode => isStackUpdate(c) ? note(t("containers.viaStack"), t("containers.viaStackHint"))
    : c.newImage && !c.recipe && blockerOf(c) ? note(blockerShort(blockerOf(c)!), blockerHint(c, blockerOf(c)!))
    : c.updateAvailable && (
    <Button size="compact-xs" variant="light" leftSection={c.baseImage ? <IconHammer size={12} /> : <IconDownload size={12} />}
      loading={updating === c.name} onClick={() => update(c)}>
      {c.baseImage ? t("containers.rebuild") : t("containers.update")}
    </Button>
  );
  const recipeButton = (row: StackRow): ReactNode => {
    const c = row.items.find((x) => x.recipe?.allowed);
    return canUpdate && c && (
      <Button size="compact-xs" variant="light" leftSection={<IconScript size={12} />} loading={updating === `${STACK}${row.project}`} onClick={() => updateViaRecipe(c.recipe!, c)}>
        {t("containers.recipeUpdate", { name: c.recipe!.name })}
      </Button>
    );
  };
  const rowAction = (row: StackRow): ReactNode => {
    if (row.group === "cleanup") {
      return manager.active && protectedBy(row, protection) === null && (
        <Tooltip label={t("manager.remove")}>
          <ActionIcon color="red" size="sm" aria-label={t("manager.removeTitle", { name: row.title })} onClick={() => manager.remove(row.items)}><IconTrash size={14} /></ActionIcon>
        </Tooltip>
      );
    }
    if (!canUpdate || row.items.length === 0) return null;
    if (row.items.some((c) => c.recipe)) return row.items.some((c) => c.recipe?.available) && recipeButton(row);
    if (row.scope === "container") return action(row.items[0]);
    if (row.items.some(isUpdate)) {
      return (
        <Button size="compact-xs" variant="light" leftSection={<IconDownload size={12} />} loading={updating === `${STACK}${row.project}`} onClick={() => updateMany(row.project)}>
          {t("containers.updateStack")}
        </Button>
      );
    }
    const held = row.items.find((c) => c.newImage && blockerOf(c));
    return held && action(held);
  };

  const shield = (row: StackRow): ReactNode => {
    const by = protectedBy(row, protection);
    // Ist der ganze Server geschützt, steht es einmal in seinem Kopf
    return by !== null && by !== "host" && (
      <Tooltip label={t(by === "part" ? "manager.protectedPartHint" : "manager.protectedHint")} multiline w={280}>
        <Badge size="sm" color="gray" leftSection={<IconShieldLock size={10} />} style={{ flexShrink: 0, cursor: "help" }}>{t("manager.protectedBadge")}</Badge>
      </Tooltip>
    );
  };

  const fileOf = (row: StackRow) => row.items.find((c) => c.composeFiles)?.composeFiles?.split(",") ?? [];
  const nameBlock = (row: StackRow) => {
    const Icon = row.project && row.scope === "stack" ? IconStack2 : IconBox;
    const only = row.items.length === 1 ? row.items[0] : null;
    const portainer = row.items.find((c) => c.portainer)?.portainer;
    const details = [
      only ? (only.name !== row.title ? only.name : null) : row.items.length > 0 ? t("containers.stackContainers", { count: row.items.length }) : null,
      portainer ? t("containers.fromPortainer") : null,
      row.scope === "container" && row.project ? t("containers.fromStack", { project: row.project }) : null,
      !row.project && only ? t("containers.standaloneHint") : null,
    ].filter(Boolean).join(" · ");
    const head = (
      <Group gap={6} wrap="nowrap" align="flex-start" style={{ minWidth: 0 }}>
        {opens(row) ? isOpen(row) ? <IconChevronDown size={16} style={{ flexShrink: 0, marginTop: 2 }} /> : <IconChevronRight size={16} style={{ flexShrink: 0, marginTop: 2 }} />
          : <Box w={16} style={{ flexShrink: 0 }} />}
        <Icon size={16} style={{ flexShrink: 0, marginTop: 2 }} opacity={0.7} />
        <div style={{ minWidth: 0 }}>
          <Text size="sm" fw={600} style={{ overflowWrap: "anywhere" }}>{row.title}</Text>
          {details && <Text size="xs" c="dimmed" style={{ overflowWrap: "anywhere" }}>{details}</Text>}
        </div>
      </Group>
    );
    return (
      <Group gap={6} wrap="wrap">
        {opens(row)
          ? <UnstyledButton onClick={() => toggleOpen(row)} aria-expanded={isOpen(row)} style={{ minWidth: 0 }}>{head}</UnstyledButton>
          : head}
        {shield(row)}
      </Group>
    );
  };
  const mono = (text: string, dimmed = false) => (
    <Text size="xs" ff="monospace" c={dimmed ? "dimmed" : undefined} style={{ overflowWrap: "anywhere" }}>
      {/* Umbruch am Schrägstrich statt mitten im Namen */}
      {text.split("/").map((part, i) => <Fragment key={i}>{i > 0 && <>/<wbr /></>}{part}</Fragment>)}
    </Text>
  );
  const imageBlock = (c: ContainerItem) => (
    <>
      {mono(c.image)}
      {c.baseImage && <Text size="xs" c="dimmed" style={{ overflowWrap: "anywhere" }}>{t("containers.base", { image: c.baseImage })}</Text>}
    </>
  );
  /** Ein Container: sein Image. Mehrere: die Compose-Datei, die Images stehen aufgeklappt darunter. */
  const sourceBlock = (row: StackRow): ReactNode => {
    if (row.items.length === 1) return imageBlock(row.items[0]);
    const files = fileOf(row);
    return files.length > 0 && (
      <Tooltip label={files.join("\n")} disabled={files.length < 2} style={{ whiteSpace: "pre" }}>
        <div>{mono(files[0] + (files.length > 1 ? ` +${files.length - 1}` : ""), true)}</div>
      </Tooltip>
    );
  };
  const stateBlock = (row: StackRow): ReactNode => {
    if (row.items.length === 1) return <StateCell c={row.items[0]} />;
    if (row.items.length === 0) return <Badge size="sm" color="gray">{t("stacks.noContainers")}</Badge>;
    const running = row.items.filter(isRunning).length;
    const last = rowLastRan(row);
    const color = row.items.some(troubled) ? (row.items.some(crashed) ? "red" : "orange") : running === row.items.length ? "teal" : running === 0 ? "gray" : "orange";
    const label = running < row.items.length ? null : row.items.some((c) => c.state === "restarting") ? t("containers.state_restarting")
      : row.items.some(troubled) ? t("containers.unhealthy") : t("containers.state_running");
    return (
      <Stack gap={2} align="flex-start">
        <Badge size="sm" color={color}>{label ?? (running === 0 ? t("containers.stackStopped") : t("containers.stackPartial", { running, count: row.items.length }))}</Badge>
        {last && <Text size="xs" c="dimmed">{t("containers.lastRan", { when: formatRelative(last) })}</Text>}
      </Stack>
    );
  };
  const registryBlock = (row: StackRow): ReactNode => {
    if (row.items.length === 0) return null;
    if (row.group === "cleanup") {
      return (
        <Group gap={4}>
          {[...new Map(row.items.map((c) => [c.cleanup, c])).values()].map((c) => (
            <Tooltip key={c.cleanup} label={blockerHint(c, c.cleanup!)} multiline w={320}>
              <Badge size="sm" color="gray" style={{ cursor: "help" }}>{blockerShort(c.cleanup!)}</Badge>
            </Tooltip>
          ))}
        </Group>
      );
    }
    const failed = failedUpdateOf(row.items);
    const recipe = row.items.find((c) => c.recipe)?.recipe;
    const fresh = row.items.filter(isUpdate).length;
    const held = row.items.filter((c) => c.newImage && !isUpdate(c)).length;
    const state = recipe
      ? recipe.available ? <Badge size="sm" color="blue">{t("containers.recipeNew")}</Badge>
        : recipe.checkedAt && !recipe.checkError ? <Badge size="sm" color="teal">{t("security.upToDate")}</Badge>
        : <Text size="xs" c="dimmed">{t("containers.recipeRow", { name: recipe.name })}</Text>
      : row.items.length === 1 ? <RegistryCell c={row.items[0]} />
      : fresh > 0 || held > 0 ? <Badge size="sm" color={fresh > 0 ? "blue" : "gray"}>{t("containers.stackNew", { count: fresh || held })}</Badge>
      : <RegistryCell c={row.items.find((c) => c.checkError && !c.pinned) ?? row.items.find((c) => c.checkedAt) ?? row.items[0]} />;
    return (
      <Stack gap={4} align="flex-start">
        {state}
        {failed && (
          <Anchor component={Link} to={`/jobs/${failed}`} underline="never" lh={1}>
            <Badge size="sm" color="red" style={{ cursor: "pointer" }}>{t("stacks.statFailed")}</Badge>
          </Anchor>
        )}
      </Stack>
    );
  };
  /** Lücken eines Stacks: wie viele seiner Container betroffen sind (dieselbe Lücke steckt oft in mehreren, eine Summe wäre falsch). */
  const vulnBlock = (row: StackRow): ReactNode => {
    if (row.items.length === 0) return null;
    const affected = row.items.filter(affectedBy);
    if (row.items.length === 1 || affected.length === 0) {
      const c = row.items.find(quietKev) ?? row.items.find((x) => x.vulns?.state !== "ok") ?? row.items[0];
      return <VulnCell c={c} onOpen={() => setVulnsOf(c.name)} />;
    }
    const tone = vulnTone(affected);
    return (
      <Group gap={4} wrap="wrap">
        <UnstyledButton display="flex" onClick={() => setToggled(flip(toggled, [row.key], !!host))}>
          <Tooltip label={affected.map((c) => `${c.name}: ${t("security.cveCount", { count: c.vulns!.count })}${vulnTone([c]).kev}`).join("\n")} style={{ whiteSpace: "pre" }}>
            <Badge size="sm" color={tone.color} style={{ cursor: "pointer" }}>{t("containers.cvesIn", { count: affected.length })}{tone.kev}</Badge>
          </Tooltip>
        </UnstyledButton>
        {row.items.some(quietKev) && <KevBadge state="NotRelevant" />}
      </Group>
    );
  };
  /** Name eines Containers im aufgeklappten Stack. */
  const containerName = (c: ContainerItem) => (
    <Group gap={6} wrap="wrap">
      <div style={{ minWidth: 0 }}>
        <Text size="sm" style={{ overflowWrap: "anywhere" }}>{c.name}</Text>
        {serviceOf(c) && serviceOf(c) !== c.name && <Text size="xs" c="dimmed">{t("containers.service", { service: serviceOf(c) })}</Text>}
      </div>
      {c.protected === "container" && <Badge size="sm" color="gray" leftSection={<IconShieldLock size={10} />}>{t("manager.protectedBadge")}</Badge>}
    </Group>
  );
  const recipeLine = (row: StackRow) => {
    const recipe = row.items.find((c) => c.recipe)?.recipe;
    return recipe && <Group gap="xs" wrap="wrap"><RecipeState recipe={recipe} />{recipeButton(row)}</Group>;
  };
  const box = (row: StackRow) => (
    <Checkbox size="xs" checked={selected.has(row.key)} onChange={() => select(flip(selected, [row.key]))} aria-label={t("stacks.selectRow", { name: row.title })} />
  );

  // --- Gruppen ------------------------------------------------------------------------------------------

  const groupHead = (group: StackGroup, list: StackRow[]) => {
    const offered = group === "active" ? list : list.filter(pickable);
    const marked = offered.filter((r) => selected.has(r.key)).length;
    const choices = [
      { label: t("stacks.pickOld", { count: 90 }), keys: offered.filter(olderThan(90)).map((r) => r.key) },
      { label: t("stacks.pickYear"), keys: offered.filter(olderThan(365)).map((r) => r.key) },
    ].filter((c) => c.keys.length > 0);
    return {
      box: selectable && (
        <Tooltip label={group === "active" ? t("stacks.selectAll") : t("stacks.selectAllStopped")} multiline maw={280}>
          <Checkbox size="xs" disabled={offered.length === 0} checked={offered.length > 0 && marked === offered.length} indeterminate={marked > 0 && marked < offered.length}
            onChange={() => select(flip(selected, offered.map((r) => r.key), marked < offered.length))} aria-label={t("stacks.selectAll")} />
        </Tooltip>
      ),
      text: (
        <Group gap={6} wrap="wrap">
          <Text size="sm" fw={700}>{t(`stacks.filter_${group}`)}</Text>
          <Badge size="sm" color="gray">{list.length}</Badge>
          {group === "cleanup" && <Text size="xs" c="dimmed">{t("containers.cleanupText")}</Text>}
        </Group>
      ),
      menu: selectable && group !== "active" && choices.length > 0 && (
        <Menu position="bottom-end" withinPortal>
          <Menu.Target>
            <Button size="compact-xs" variant="light" leftSection={<IconCheckbox size={12} />} rightSection={<IconChevronDown size={12} />}>{t("stacks.pick")}</Button>
          </Menu.Target>
          <Menu.Dropdown>
            {choices.map((c) => <Menu.Item key={c.label} onClick={() => select(new Set(c.keys))}>{c.label} ({c.keys.length})</Menu.Item>)}
          </Menu.Dropdown>
        </Menu>
      ),
    };
  };
  const sections = groups.map((group) => ({ group, list: rows.filter((r) => r.group === group) })).filter((s) => s.list.length > 0)
    .map((s) => ({ ...s, head: groupHead(s.group, s.list) }));

  const sortHead = (key: SortKey, label: string) => (
    <Table.Th aria-sort={sort === key ? "ascending" : undefined}>
      <UnstyledButton onClick={() => setSort(key)} fz="inherit" fw="inherit">
        <Group gap={4} wrap="nowrap">{label}{sort === key && <IconArrowDown size={12} />}</Group>
      </UnstyledButton>
    </Table.Th>
  );
  const shade = "var(--mantine-color-default-hover)";
  const hostLink = hostId ? `/hosts/${hostId}?tab=containers` : null;
  const stackTotal = all.filter((r) => r.group !== "cleanup").length;
  const title = t("containers.stackCount", { count: stackTotal });
  const description = [
    host ? host.siteName : null,
    host ? title : null,
    t("containers.stackContainers", { count: containers.length }),
    t("security.freshness", { seen: formatRelative(seen), checked: formatRelative(checked) }),
  ].filter(Boolean).join(" · ");

  // --- Leiste für die Auswahl ---------------------------------------------------------------------------

  const startable = picked.filter((c) => !isRunning(c));
  const stoppable = picked.filter(isRunning);
  const updatable = picked.filter((c) => c.updateAvailable);
  const deletable = picked.filter((c) => !c.protected);
  const unprotected = chosen.filter((r) => ["part", null].includes(protectedBy(r, protection)));
  const guarded = chosen.filter((r) => protectedBy(r, protection) === r.scope);
  const many = (op: "start" | "stop" | "restart", list: ContainerItem[]) => manager.lifecycle(op, list, t("manager.manyTitle", { action: t(`manager.${op}`), count: list.length }));
  const protectSelected = async (list: StackRow[], on: boolean) => {
    await manager.protect(protectTarget(list), on);
    select(NOTHING);
  };

  return (
    <>
      <Card p={0}>
        {hostId && (
          <Stack gap="xs" px="md" py="sm">
            <Group justify="space-between" align="flex-start" gap="xs" wrap="wrap">
              <div style={{ minWidth: 0 }}>
                <Group gap={6} wrap="wrap">
                  {host ? <IconServer size={18} /> : <IconStack2 size={18} />}
                  <Text fw={700}>{host && hostLink ? <Anchor component={Link} to={hostLink} inherit c="inherit">{host.name}</Anchor> : title}</Text>
                  {protection?.host && (
                    <Tooltip label={t("manager.protectedHint")} multiline w={280}>
                      <Badge size="sm" color="gray" leftSection={<IconShieldLock size={10} />} style={{ cursor: "help" }}>{t("manager.protectedHost")}</Badge>
                    </Tooltip>
                  )}
                </Group>
                <Text size="xs" c="dimmed" mt={2}>{description}</Text>
              </div>
              {/* Karten-Aktionen (Styleguide 9: compact-xs light) */}
              <Group gap="xs" wrap="wrap">
                {canUpdate && updatableCount > 0 && (
                  <Button size="compact-xs" variant="light" leftSection={<IconDownload size={12} />} loading={updating === ALL} onClick={() => updateMany(null)}>
                    {t("containers.updateAll", { count: updatableCount })}
                  </Button>
                )}
                {can.operate && <Button size="compact-xs" variant="light" leftSection={<IconRefresh size={12} />} loading={busy} onClick={() => void recheck()}>{t("security.recheck")}</Button>}
                {manager.toolbar}
                {manager.hostMenu}
              </Group>
            </Group>
            <Group gap="xs" wrap="wrap"><StackSummary containers={containers} /></Group>
            {can.operate && !isOn("AppUpdates") && countUpdates(containers) > 0 && <FeatureOffHint feature="AppUpdates" />}
            {/* Im Inventar steht der Hinweis einmal oben auf der Seite */}
            {!host && !isOn("ContainerChecks") && <FeatureOffHint feature="ContainerChecks" />}
            {/* Gibt es etwas aufzuräumen, steht auch, warum sich hier nichts löschen lässt */}
            {all.some((r) => r.group === "cleanup") ? manager.removeHint : manager.hint}
            {!view && all.length > 5 && <StackFilterBar count={countFilters(found)} filter={filter} onFilter={setOwnFilter} query={ownQuery} onQuery={setOwnQuery} />}
          </Stack>
        )}

        {rows.length === 0 ? (
          <Text size="sm" c="dimmed" px="md" pb="md">{t("stacks.noMatch")}</Text>
        ) : (
          <Box style={{ borderTop: subtle }}>
            {/* Feste Spaltenbreiten: Die Listen aller Server fluchten */}
            <Table.ScrollContainer minWidth={wide ? 1020 : 940} visibleFrom="sm">
              <Table layout="fixed">
                <colgroup>
                  {selectable && <col style={{ width: 44 }} />}
                  <col />
                  {wide && <col />}
                  <col style={{ width: wide ? 210 : 150 }} />
                  <col style={{ width: wide ? 180 : 155 }} />
                  {showCves && <col style={{ width: wide ? 215 : 190 }} />}
                  {actionColumn && <col style={{ width: wide ? 216 : 200 }} />}
                </colgroup>
                <Table.Thead>
                  <Table.Tr>
                    {selectable && <Table.Th />}
                    {sortHead("name", t("stacks.colStack"))}
                    {wide && <Table.Th>{t("stacks.colSource")}</Table.Th>}
                    {sortHead("state", t("stacks.colStatus"))}
                    {sortHead("registry", t("security.registry"))}
                    {showCves && sortHead("cves", t("containers.cves"))}
                    {actionColumn && <Table.Th />}
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {sections.map(({ group, list, head }) => [
                    <Table.Tr key={group} style={{ background: shade }}>
                      {selectable && <Table.Td>{head.box}</Table.Td>}
                      <Table.Td colSpan={columns - (selectable ? 1 : 0)}>
                        <Group justify="space-between" gap="xs" wrap="nowrap">{head.text}{head.menu}</Group>
                      </Table.Td>
                    </Table.Tr>,
                    ...list.flatMap((row) => [
                      <Table.Tr key={row.key}>
                        {selectable && <Table.Td>{box(row)}</Table.Td>}
                        <Table.Td>{nameBlock(row)}{!wide && <Box pl={44} mt={2}>{sourceBlock(row)}</Box>}</Table.Td>
                        {wide && <Table.Td>{sourceBlock(row)}</Table.Td>}
                        <Table.Td>{stateBlock(row)}</Table.Td>
                        <Table.Td>{registryBlock(row)}</Table.Td>
                        {showCves && <Table.Td>{vulnBlock(row)}</Table.Td>}
                        {actionColumn && <Table.Td><Group gap={6} wrap="nowrap" justify="flex-end">{rowAction(row)}{manager.stackMenu(row)}</Group></Table.Td>}
                      </Table.Tr>,
                      isOpen(row) && recipeLine(row) && (
                        <Table.Tr key={`${row.key}:recipe`}>
                          {selectable && <Table.Td />}
                          <Table.Td colSpan={columns - (selectable ? 1 : 0)} pl={54}>{recipeLine(row)}</Table.Td>
                        </Table.Tr>
                      ),
                      ...(isOpen(row) ? row.items : []).map((c) => (
                        <Table.Tr key={`${row.key}:${c.name}`}>
                          {selectable && <Table.Td />}
                          <Table.Td pl={54}>{containerName(c)}{!wide && imageBlock(c)}</Table.Td>
                          {wide && <Table.Td>{imageBlock(c)}</Table.Td>}
                          <Table.Td><StateCell c={c} /></Table.Td>
                          <Table.Td>{row.group === "cleanup" ? null : <RegistryCell c={c} />}</Table.Td>
                          {showCves && <Table.Td><VulnCell c={c} onOpen={() => setVulnsOf(c.name)} /></Table.Td>}
                          {actionColumn && (
                            <Table.Td><Group gap={6} wrap="nowrap" justify="flex-end">{canUpdate && row.group !== "cleanup" && action(c)}{manager.containerMenu(c)}</Group></Table.Td>
                          )}
                        </Table.Tr>
                      )),
                    ]),
                  ])}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>

            <Box hiddenFrom="sm">
              {sections.map(({ group, list, head }) => (
                <Box key={group}>
                  <Group px="md" py="xs" gap="sm" wrap="nowrap" align="flex-start" style={{ background: shade, borderBottom: subtle }}>
                    {head.box}
                    <Stack gap={6} align="flex-start" style={{ flex: 1, minWidth: 0 }}>{head.text}{head.menu}</Stack>
                  </Group>
                  {list.map((row) => (
                    <Box key={row.key} className="mobile-row" style={{ cursor: "default" }}>
                      <Group justify="space-between" align="flex-start" wrap="nowrap" gap="sm">
                        {selectable && <Box pt={2}>{box(row)}</Box>}
                        <Stack gap={6} style={{ minWidth: 0, flex: 1 }}>
                          {nameBlock(row)}
                          {sourceBlock(row)}
                          {stateBlock(row)}
                          <Group gap="xs" align="flex-start" wrap="wrap">
                            {registryBlock(row)}
                            {showCves && row.items.some(hasVulnInfo) && vulnBlock(row)}
                          </Group>
                          {rowAction(row) && <Box>{rowAction(row)}</Box>}
                        </Stack>
                        {manager.stackMenu(row)}
                      </Group>
                      {isOpen(row) && (
                        <Stack gap="sm" mt="sm" pl="md" ml={6} style={{ borderLeft: subtle }}>
                          {recipeLine(row)}
                          {row.items.map((c) => (
                            <Group key={c.name} justify="space-between" align="flex-start" wrap="nowrap" gap="sm">
                              <Stack gap={6} style={{ minWidth: 0, flex: 1 }}>
                                <div>{containerName(c)}{imageBlock(c)}</div>
                                <StateCell c={c} />
                                <Group gap="xs" align="flex-start" wrap="wrap">
                                  {row.group !== "cleanup" && <RegistryCell c={c} />}
                                  {showCves && hasVulnInfo(c) && <VulnCell c={c} onOpen={() => setVulnsOf(c.name)} />}
                                </Group>
                                {canUpdate && row.group !== "cleanup" && action(c)}
                              </Stack>
                              {manager.containerMenu(c)}
                            </Group>
                          ))}
                        </Stack>
                      )}
                    </Box>
                  ))}
                </Box>
              ))}
            </Box>
          </Box>
        )}
      </Card>

      {/* Aktionsleiste für die Auswahl (wie in der Host-Liste) */}
      <Affix position={{ bottom: 20, left: 0, right: 0 }} zIndex={150}>
        <Transition transition="slide-up" mounted={selectable && chosen.length > 0}>
          {(styles) => (
            <Group justify="center" style={styles} px="md">
              <Paper className="glass" p="sm" radius="xl" shadow="xl" withBorder style={{ maxWidth: "100%" }}>
                <Group gap="xs" wrap="wrap" justify="center">
                  <Badge size="lg" variant="gradient" radius="xl">{t("hostsPage.selected", { count: chosen.length })}</Badge>
                  {manager.active && startable.length > 0 && (
                    <Button size="sm" variant="light" leftSection={<IconPlayerPlay size={16} />} onClick={() => many("start", startable)}>{t("manager.start")}</Button>
                  )}
                  {manager.active && stoppable.length > 0 && (
                    <>
                      <Button size="sm" variant="light" leftSection={<IconRotateClockwise size={16} />} onClick={() => many("restart", stoppable)}>{t("manager.restart")}</Button>
                      <Button size="sm" variant="light" leftSection={<IconPlayerStop size={16} />} onClick={() => many("stop", stoppable)}>{t("manager.stop")}</Button>
                    </>
                  )}
                  {canUpdate && updatable.length > 0 && (
                    <Button size="sm" variant="light" leftSection={<IconDownload size={16} />} onClick={() => updateMany(null, picked)}>{t("containers.updateSelected", { count: updatable.length })}</Button>
                  )}
                  {manager.canProtect && !protection?.host && unprotected.length > 0 && (
                    <Button size="sm" variant="light" leftSection={<IconShieldLock size={16} />} onClick={() => void protectSelected(unprotected, true)}>{t("manager.protect")}</Button>
                  )}
                  {manager.canProtect && !protection?.host && unprotected.length === 0 && guarded.length > 0 && (
                    <Button size="sm" variant="light" leftSection={<IconShieldOff size={16} />} onClick={() => void protectSelected(guarded, false)}>{t("manager.unprotect")}</Button>
                  )}
                  {manager.active && deletable.length > 0 && (
                    <Button size="sm" variant="light" color="red" leftSection={<IconTrash size={16} />} onClick={() => manager.remove(picked)}>{t("manager.removeSelected", { count: deletable.length })}</Button>
                  )}
                  <Tooltip label={t("hostsPage.clearSelection")}>
                    <ActionIcon variant="subtle" color="gray" radius="xl" onClick={() => select(NOTHING)} aria-label={t("hostsPage.clearSelection")}><IconX size={18} /></ActionIcon>
                  </Tooltip>
                </Group>
              </Paper>
            </Group>
          )}
        </Transition>
      </Affix>

      {hostId && <ContainerVulnModal hostId={hostId} name={vulnsOf} idle={!containers.some((c) => c.name === vulnsOf && isRunning(c))} onClose={() => setVulnsOf(null)} />}
      {manager.dialogs}
    </>
  );
}
