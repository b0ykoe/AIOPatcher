import { useEffect, useState, type ReactNode } from "react";
import { Link, useNavigate } from "react-router";
import { ActionIcon, Alert, Anchor, Badge, Box, Button, Card, Group, Loader, Modal, Select, Stack, Switch, Table, Text, Tooltip, UnstyledButton } from "@mantine/core";
import { IconAlertTriangle, IconArrowRight, IconArrowsSort, IconBox, IconDownload, IconEraser, IconHammer, IconInfoCircle, IconRefresh, IconScript, IconServer, IconStack2, IconTrash } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type ContainerItem, type ContainerManagement, type ContainerRecipe, type ContainerVulnList } from "../api";
import { useCan } from "../App";
import { blockerLong, blockerOf, blockerShort, countUpdates, failedUpdateOf, isRunning, isStackUpdate, isUpdate, projectOf } from "../containers";
import { FeatureOffHint, useFeatures } from "../features";
import { t as tGlobal } from "../i18n";
import { CardTitle, confirmAction, errorText, notifyError, notifySuccess } from "./ui";
import { useContainerManager } from "./ContainerManager";
import { RecipeState } from "./RecipeState";
import { confirmStackUpdate } from "./stackUpdate";

type SortKey = "name" | "image" | "state" | "registry" | "cves";

/** Registry-Spalte: neues Image zuerst (App mit Update-Skript: neue Version), dann Probleme, dann der Rest. */
const registryRank = (c: ContainerItem) => (isUpdate(c) || c.recipe?.available ? 0 : c.pinned || (c.localImage && !c.baseImage) ? 4 : c.checkError ? 1 : c.checkedAt ? 3 : 2);

/** So lange gilt ein Absturz als aktuell. Was seit Wochen mit Exit 137 steht, hat jemand gestoppt und vergessen: kein Alarm. */
const CRASH_DAYS = 7;

/** Vor Kurzem mit Fehler beendet. */
const crashed = (c: ContainerItem) => ["exited", "dead"].includes((c.state ?? "").toLowerCase()) && c.exitCode !== 0
  && (!c.finishedAt || Date.now() - new Date(c.finishedAt).getTime() < CRASH_DAYS * 86_400_000);

/** Braucht einen Blick: abgestürzt, ungesund oder startet immer wieder neu. */
const troubled = (c: ContainerItem) => crashed(c) || c.state === "restarting" || (c.state === "running" && c.health === "unhealthy");

/** Status: Auffälliges zuerst (abgestürzt, ungesund, startet neu), dann laufende, zuletzt gestoppte. */
const stateRank = (c: ContainerItem) => {
  const state = (c.state ?? "").toLowerCase();
  if (crashed(c)) return 0;
  if (state === "running" && c.health === "unhealthy") return 1;
  if (state === "restarting") return 2;
  if (state === "running") return 3;
  if (state === "paused") return 4;
  return 5;
};

/** CVEs: aktiv ausgenutzte zuerst, dann nach Anzahl; was nicht läuft, ist nicht angreifbar und kommt danach. */
const cveRank = (c: ContainerItem) => (c.vulns?.state !== "ok" ? 1 : -(c.vulns.kev * 1000 + c.vulns.count) * (isRunning(c) ? 1000 : 1));

const compare: Record<SortKey, (a: ContainerItem, b: ContainerItem) => number> = {
  name: (a, b) => a.name.localeCompare(b.name),
  image: (a, b) => a.image.localeCompare(b.image),
  state: (a, b) => stateRank(a) - stateRank(b),
  registry: (a, b) => registryRank(a) - registryRank(b),
  cves: (a, b) => cveRank(a) - cveRank(b),
};

const stateLabel = {
  running: "containers.state_running",
  exited: "containers.state_exited",
  dead: "containers.state_dead",
  restarting: "containers.state_restarting",
  paused: "containers.state_paused",
  created: "containers.state_created",
  removing: "containers.state_removing",
} as const;

/** Wann ein Container, der nicht läuft, zuletzt lief; null, wenn er läuft oder es nicht bekannt ist. */
const lastRan = (c: ContainerItem) => (["exited", "dead", "created"].includes((c.state ?? "").toLowerCase()) ? c.finishedAt : null);

/** Status mit Farbe: läuft (grün), ungesund (orange), abgestürzt (rot), sonst beendet (grau); darunter seit wann bzw. letzter Lauf und Exit-Code. */
function StateCell({ c }: { c: ContainerItem }) {
  const { t } = useTranslation();
  const state = (c.state ?? "").toLowerCase();
  const stopped = state === "exited" || state === "dead";
  const color = state === "running" ? (c.health === "unhealthy" ? "orange" : "teal")
    : stopped ? (crashed(c) ? "red" : "gray")
    : state === "restarting" ? "yellow" : "gray";
  const label = state === "running" && c.health === "unhealthy" ? t("containers.unhealthy")
    : state in stateLabel ? t(stateLabel[state as keyof typeof stateLabel]) : (c.state ?? "–");
  const ended = lastRan(c);
  const details = [
    state === "running" && c.startedAt ? t("containers.since", { when: formatRelative(c.startedAt) }) : null,
    ended ? t("containers.lastRan", { when: formatRelative(ended) }) : null,
    stopped && c.exitCode != null ? t("containers.exitCode", { code: c.exitCode }) : null,
  ].filter((x) => x !== null);
  const hint = [c.restartPolicy ? t("containers.restartPolicy", { policy: c.restartPolicy }) : null, ended ? t("containers.lastRan", { when: formatDateTime(ended) }) : null]
    .filter(Boolean).join("\n");
  return (
    <Stack gap={2} align="flex-start">
      <Tooltip label={hint} disabled={!hint} style={{ whiteSpace: "pre" }}>
        <Badge size="sm" variant="light" color={color}>{label}</Badge>
      </Tooltip>
      {details.map((d) => <Text key={d} size="xs" c="dimmed" style={{ whiteSpace: "nowrap" }}>{d}</Text>)}
    </Stack>
  );
}

function RegistryCell({ c }: { c: ContainerItem }) {
  const { t } = useTranslation();
  // App mit eigenem Update-Skript: Das Skript aktualisiert alle zusammen, der Stand steht im Kopf des Stacks
  if (c.recipe) {
    return (
      <Tooltip label={t("containers.recipeRowHint", { app: c.recipe.app, name: c.recipe.name })} multiline w={300}>
        <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{t("containers.recipeRow", { name: c.recipe.name })}</Text>
      </Tooltip>
    );
  }
  if (c.localImage && !c.baseImage) {
    return (
      <Tooltip label={t("containers.localBuildHint")} multiline w={300}>
        <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{t("containers.localBuild")}</Text>
      </Tooltip>
    );
  }
  if (c.pinned || c.updateBlocker === "pinned") return <Text size="xs" c="dimmed">{t("security.pinned")}</Text>;
  if (c.checkError) {
    return (
      <Tooltip label={c.checkError} multiline w={300}>
        <Text size="xs" c="dimmed">{t("security.checkFailed")}</Text>
      </Tooltip>
    );
  }
  const base = c.baseImage ? t("containers.baseHint", { image: c.baseImage }) : null;
  if (isUpdate(c)) {
    return (
      <Tooltip label={base} disabled={!base} multiline w={300}>
        <Badge size="sm" color="blue">{c.baseImage ? t("containers.baseNew") : t("security.newImage")}</Badge>
      </Tooltip>
    );
  }
  // Neues Image da, aber nicht von hier aus: kein Update, das jemand hier erledigen könnte (grau; der Grund steht daneben)
  if (c.newImage && blockerOf(c)) return <Badge size="sm" color="gray">{t("security.newImage")}</Badge>;
  if (c.checkedAt) {
    return (
      <Tooltip label={[base, t("security.checked", { when: formatRelative(c.checkedAt) })].filter(Boolean).join(" ")} multiline w={300}>
        <Badge size="sm" color="teal">{t("security.upToDate")}</Badge>
      </Tooltip>
    );
  }
  return <Text size="xs" c="dimmed">…</Text>;
}

/**
 * CVE-Spalte: Anzahl relevanter Lücken im Image (KEV rot), sonst warum es (noch) keine Angabe gibt. Läuft der Container nicht,
 * ist die Lücke gerade nicht angreifbar: gleiche Angabe, aber grau.
 */
function VulnCell({ c, onOpen }: { c: ContainerItem; onOpen: () => void }) {
  const { t } = useTranslation();
  const v = c.vulns;
  if (!v || v.state === "off") return null;
  if (v.state === "ok") {
    return v.count === 0 ? (
      <Tooltip label={t("containers.cvesNoneHint", { count: v.packages, os: v.os ?? "", when: formatRelative(v.scannedAt) })} multiline w={300}>
        <Badge size="sm" variant="light" color="teal">{t("containers.cvesNone")}</Badge>
      </Tooltip>
    ) : (
      <UnstyledButton onClick={onOpen} aria-label={t("containers.vulnTitle", { name: c.name })}>
        <Tooltip label={t("containers.cvesIdleHint")} disabled={isRunning(c)} multiline w={300}>
          <Badge size="sm" color={!isRunning(c) ? "gray" : v.kev > 0 ? "red" : "orange"} style={{ cursor: "pointer" }}>
            {t("security.cveCount", { count: v.count })}{v.kev > 0 ? " · KEV" : ""}
          </Badge>
        </Tooltip>
      </UnstyledButton>
    );
  }
  const [label, hint] = v.state === "pending" ? ["…", t("containers.cvesPending")]
    : v.state === "agent" ? [t("containers.cvesAgent"), t("containers.cvesAgentHint")]
    : [t("containers.cvesUnsupported"), v.error ?? ""];
  return (
    <Tooltip label={hint} multiline w={300}>
      <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{label}</Text>
    </Tooltip>
  );
}

/** Relevante Lücken im Image eines Containers. */
function ContainerVulnModal({ hostId, name, onClose }: { hostId: string; name: string | null; onClose: () => void }) {
  const { t, i18n } = useTranslation();
  const [data, setData] = useState<ContainerVulnList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [showUnimportant, setShowUnimportant] = useState(false);

  useEffect(() => {
    if (!name) return;
    setData(null);
    setError(null);
    api.get<ContainerVulnList>(`/api/hosts/${hostId}/containers/${encodeURIComponent(name)}/vulnerabilities`).then(setData).catch((e) => setError(errorText(e)));
  }, [hostId, name]);

  const percent = (n: number | null) => (n == null ? "–" : `${(n * 100).toLocaleString(i18n.language, { maximumFractionDigits: 1 })} %`);
  // Aktiv ausgenutztes bleibt immer sichtbar, auch wenn Debian es fuer unwichtig haelt.
  const boring = (v: { unimportant: boolean; isKev: boolean }) => v.unimportant && !v.isKev;
  const hidden = (data?.items ?? []).filter(boring).length;
  const shown = (data?.items ?? []).filter((v) => showUnimportant || !boring(v));

  return (
    <Modal opened={name !== null} onClose={onClose} size="xl" title={<Text fw={700}>{t("containers.vulnTitle", { name: name ?? "" })}</Text>}>
      {error && <Alert color="red" icon={<IconAlertTriangle size={18} />}>{error}</Alert>}
      {!error && !data && <Loader size="sm" />}
      {data && (
        <Stack gap="sm">
          <Text size="sm" c="dimmed">{t("containers.vulnIntro", { image: data.image, os: data.os ?? "–", count: data.packages })}</Text>
          {/* Was Debian als unwichtig führt, steht hinter einem Schalter – außer es wird aktiv ausgenutzt (KEV). */}
          {hidden > 0 && (
            <Switch size="xs" checked={showUnimportant} onChange={(e) => setShowUnimportant(e.currentTarget.checked)}
              label={t("containers.showUnimportant", { count: hidden })} description={t("containers.unimportantHint")} />
          )}
          {shown.length === 0 ? <Text size="sm">{t(hidden > 0 ? "containers.vulnOnlyUnimportant" : "containers.vulnEmpty")}</Text> : (
            <Table.ScrollContainer minWidth={560}>
              <Table>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t("containers.colCve")}</Table.Th>
                    <Table.Th>{t("containers.colPackage")}</Table.Th>
                    <Table.Th>{t("containers.colVersion")}</Table.Th>
                    <Table.Th ta="right">EPSS</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {shown.map((v) => (
                    <Table.Tr key={`${v.cve}-${v.package}`}>
                      <Table.Td>
                        <Group gap={6} wrap="nowrap">
                          <Anchor component={Link} to={`/cves/${v.cve}`} size="sm" ff="monospace">{v.cve}</Anchor>
                          {v.isKev && (
                            <Tooltip label={v.kevName ?? "KEV"} disabled={!v.kevName}>
                              <Badge size="xs" color="red">KEV</Badge>
                            </Tooltip>
                          )}
                          {v.unimportant && (
                            <Tooltip label={t("containers.unimportantHint")} multiline w={320}>
                              <Badge size="xs" color="gray" variant="outline">{t("security.unimportant")}</Badge>
                            </Tooltip>
                          )}
                        </Group>
                      </Table.Td>
                      <Table.Td>
                        <Text size="sm">{v.installed ?? v.package}</Text>
                        {/* OSV kennt nur Quellpakete: "apache2" ist hier apache2-utils */}
                        {v.installed && <Text size="xs" c="dimmed">{t("containers.colSource", { name: v.package })}</Text>}
                      </Table.Td>
                      <Table.Td><Text size="xs" ff="monospace" c="dimmed">{v.installedVersion ?? "–"}</Text></Table.Td>
                      <Table.Td ta="right" style={{ fontVariantNumeric: "tabular-nums" }}>{percent(v.epss)}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
          <Text size="xs" c="dimmed">{t("containers.vulnFix")}</Text>
          {data.scannedAt && <Text size="xs" c="dimmed">{t("containers.scanned", { when: formatRelative(data.scannedAt) })}</Text>}
        </Stack>
      )}
    </Modal>
  );
}

const ALL = "__all";
const STACK = "__stack:";
/** Container-Namen beginnen unter dem Stack-Namen (Kartenrand + Icon + Abstand). */
const STACK_INDENT = 40;

const serviceOf = (c: ContainerItem) => c.compose?.split("/").slice(1).join("/") || null;

/** Ein Stack: Compose-Projekt, oder ein einzelner Container ohne Compose (eigene Einheit mit einem Container). */
export interface ContainerStack {
  key: string;
  project: string | null;
  title: string;
  items: ContainerItem[];
}

/**
 * Je Compose-Projekt ein Stack, ein Container ohne Compose ist ein Stack für sich; Reihenfolge nach dem ersten Container. Was
 * übrig geblieben ist (cleanup), gehört zu keinem Stack mehr und steht im Bereich "Aufräumen".
 */
export function containerStacks(containers: ContainerItem[]): ContainerStack[] {
  return containers.filter((c) => !c.cleanup).reduce<ContainerStack[]>((acc, c) => {
    const project = projectOf(c);
    const key = project ? `compose:${project}` : `single:${c.name}`;
    const stack = acc.find((s) => s.key === key);
    if (stack) stack.items.push(c);
    else acc.push({ key, project, title: project ?? c.name, items: [c] });
    return acc;
  }, []);
}

/** Tabelle mit festen Spaltenbreiten: in allen Karten gleich, die Spalten fluchten. Am Telefon stattdessen die Liste. */
function ContainerRows({ showCves, actionColumn, mobile, children }: { showCves: boolean; actionColumn: boolean; mobile: ReactNode; children: ReactNode }) {
  return (
    <Box style={{ borderTop: "1px solid var(--mantine-color-default-border)" }}>
      <Table.ScrollContainer minWidth={720} visibleFrom="sm">
        <Table layout="fixed">
          <colgroup>
            <col />
            <col />
            <col style={{ width: 160 }} />
            <col style={{ width: 130 }} />
            {showCves && <col style={{ width: 110 }} />}
            {actionColumn && <col style={{ width: 176 }} />}
          </colgroup>
          <Table.Tbody>{children}</Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      <Box hiddenFrom="sm">{mobile}</Box>
    </Box>
  );
}

/**
 * Karte eines Stacks (wie Portainer): Kopf mit Name, Status, Anzahl und Compose-Datei, neuen Images und "Stack aktualisieren"
 * (Apps mit eigenem Update-Skript: Version und Knopf für das Skript), darunter die Container. Am Desktop eine Tabelle mit festen Spaltenbreiten (in allen Karten gleich, die Spalten fluchten),
 * am Telefon eine Liste.
 */
function StackCard({ stack, showCves, canUpdate, loading, onUpdate, onRecipe, children, mobile, link, menu, actionColumn }: {
  stack: ContainerStack; showCves: boolean; canUpdate: boolean; loading: boolean; onUpdate: () => void; children: ReactNode; mobile: ReactNode;
  /** Update-Skript der App starten */
  onRecipe: (recipe: ContainerRecipe, container: ContainerItem) => void;
  /** Mini-Docker-Manager: Menü des Stacks (null = aus) */
  menu: ReactNode;
  /** letzte Spalte (Update-Knopf, Menü) vorhanden */
  actionColumn: boolean;
  /** Link auf den Containers-Reiter des Hosts (nur außerhalb der Host-Seite) */
  link: string | null;
}) {
  const { t } = useTranslation();
  const { project, items } = stack;
  const running = items.filter((c) => (c.state ?? "").toLowerCase() === "running").length;
  const [color, label] = running === items.length ? ["teal", t("containers.state_running")]
    : running === 0 ? [items.some(crashed) ? "red" : "gray", t("containers.stackStopped")]
    : ["orange", t("containers.stackPartial", { running, count: items.length })];
  const fresh = items.filter(isUpdate).length;
  const failedJob = failedUpdateOf(items);
  const portainer = items.find((c) => c.portainer)?.portainer;
  const withRecipe = items.find((c) => c.recipe);
  const recipe = withRecipe?.recipe;
  // Am Telefon ist neben dem Namen kein Platz für die langen Knöpfe, dort stehen sie darunter
  const recipeButton = canUpdate && withRecipe && recipe?.allowed && (
    <Button size="compact-xs" variant="light" leftSection={<IconScript size={12} />} loading={loading} onClick={() => onRecipe(recipe, withRecipe)}>
      {t("containers.recipeUpdate", { name: recipe.name })}
    </Button>
  );
  const stackButton = canUpdate && project && fresh > 0 && (
    <Button size="compact-xs" variant="light" leftSection={<IconDownload size={12} />} loading={loading} onClick={onUpdate}>
      {t("containers.updateStack")}
    </Button>
  );
  const files = items.find((c) => c.composeFiles)?.composeFiles?.split(",") ?? [];
  const Icon = project ? IconStack2 : IconBox;
  const description = (
    <>
      {t("containers.stackContainers", { count: items.length })}
      {" · "}
      {portainer ? (
        <Tooltip label={portainer.portainer}><Text span inherit>{t("containers.fromPortainer")}</Text></Tooltip>
      ) : project ? (
        files.length > 0 ? (
          <Tooltip label={files.join("\n")} disabled={files.length < 2} style={{ whiteSpace: "pre" }}>
            <Text span inherit ff="monospace" style={{ wordBreak: "break-all" }}>{files[0]}{files.length > 1 ? ` +${files.length - 1}` : ""}</Text>
          </Tooltip>
        ) : "Compose"
      ) : t("containers.standaloneHint")}
    </>
  );
  return (
    <Card p={0}>
      <CardTitle inset icon={<Icon size={18} style={{ flexShrink: 0 }} opacity={0.7} />} badge={
        <>
          <Badge size="sm" color={color} style={{ flexShrink: 0 }}>{label}</Badge>
          {failedJob && (
            <Anchor component={Link} to={`/jobs/${failedJob}`} underline="never" style={{ flexShrink: 0, lineHeight: 1 }}>
              <Badge size="sm" color="red" style={{ cursor: "pointer" }}>{t("stacks.statFailed")}</Badge>
            </Anchor>
          )}
        </>
      }
        description={description}
        actions={(fresh > 0 || (canUpdate && recipe?.allowed) || link || menu) && (
          <>
            {fresh > 0 && <Badge size="sm" color="blue" visibleFrom="sm">{t("containers.stackNew", { count: fresh })}</Badge>}
            {stackButton && <Box visibleFrom="sm">{stackButton}</Box>}
            {recipeButton && <Box visibleFrom="sm">{recipeButton}</Box>}
            {link && (
              <Tooltip label={t("containers.openOnHost")}>
                <ActionIcon component={Link} to={link} variant="light" size="sm" aria-label={t("containers.openOnHost")}>
                  <IconArrowRight size={14} />
                </ActionIcon>
              </Tooltip>
            )}
            {menu}
          </>
        )}>
        {stack.title}
      </CardTitle>
      {stackButton && <Box px="md" pb="sm" hiddenFrom="sm">{stackButton}</Box>}
      {recipe && (
        <Stack gap="xs" px="md" pb="sm" align="flex-start">
          <RecipeState recipe={recipe} />
          {recipeButton && <Box hiddenFrom="sm">{recipeButton}</Box>}
        </Stack>
      )}
      <ContainerRows showCves={showCves} actionColumn={actionColumn} mobile={mobile}>{children}</ContainerRows>
    </Card>
  );
}

const sortLabels = {
  state: "jobs.colStatus",
  name: "sitesPage.name",
  registry: "security.registry",
  cves: "containers.cves",
} as const satisfies Record<Exclude<SortKey, "image">, string>;

/**
 * Container eines Hosts. Oben auf einen Blick: wie viele Updates, was läuft, was klemmt, was weg kann. Darunter je Stack eine
 * Karte (Compose-Projekt oder einzelner Container ohne Compose): Status (auch gestoppte), neuere Images in der Registry bzw.
 * neues Basis-Image bei selbst gebauten, relevante Lücken im Image. Sortierung oben (Standard: Auffälliges zuerst), die Stacks
 * folgen ihrem ersten Container. Überbleibsel alter Stacks stehen getrennt am Ende ("Aufräumen"). Bringt seine Karten selbst mit.
 */
export function ContainerTable({ containers, hostId, onRechecked, host, onlyOutdated = false, management }: {
  containers: ContainerItem[]; hostId?: string; onRechecked?: () => void;
  /** Inventar → Stacks: Host als Überschrift (Link auf seinen Containers-Reiter), je Stack ein Link dorthin. */
  host?: { name: string; siteName: string | null };
  /** nur Stacks mit Updates, ohne Aufräumen */
  onlyOutdated?: boolean;
  /** Mini-Docker-Manager: was Agent und lokale Policy des Hosts erlauben */
  management?: ContainerManagement | null;
}) {
  const can = useCan();
  const { isOn } = useFeatures();
  const canUpdate = !!hostId && can.operate && isOn("AppUpdates");
  const manager = useContainerManager(hostId, management);
  const actionColumn = canUpdate || manager.active;
  const showCves = containers.some((c) => c.vulns && c.vulns.state !== "off");
  const [busy, setBusy] = useState(false);
  const [vulnsOf, setVulnsOf] = useState<string | null>(null);
  const seen = containers.map((c) => c.seenAt).filter((x): x is string => !!x).sort().at(-1) ?? null;
  const checked = containers.map((c) => c.checkedAt).filter((x): x is string => !!x).sort().at(0) ?? null;

  // Neu prüfen: Registry sofort, der Agent meldet seine Container beim nächsten Abruf (Sekunden bis wenige Minuten)
  const recheck = async () => {
    if (!hostId) return;
    setBusy(true);
    try {
      await api.post(`/api/hosts/${hostId}/containers/recheck`);
      notifySuccess(tGlobal("security.recheckStarted"));
      onRechecked?.();
    } catch (e) {
      notifyError(e);
    } finally {
      setBusy(false);
    }
  };
  const { t } = useTranslation();
  const [updating, setUpdating] = useState<string | null>(null);
  const navigate = useNavigate();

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
      onConfirm: async () => {
        setUpdating(c.name);
        try {
          const job = await api.post<{ id: string }>(`/api/hosts/${hostId}/containers/${encodeURIComponent(c.name)}/update`);
          notifySuccess(t("containers.updateStarted", { name: c.name }));
          navigate(`/jobs/${job.id}`); // Live-Log des Jobs
        } catch (e) {
          notifyError(e);
        } finally {
          setUpdating(null);
        }
      },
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
      onConfirm: async () => {
        setUpdating(`${STACK}${projectOf(c)}`);
        try {
          const job = await api.post<{ id: string }>(`/api/hosts/${hostId}/containers/${encodeURIComponent(c.name)}/update`);
          notifySuccess(t("containers.recipeStarted", { name: recipe.name }));
          navigate(`/jobs/${job.id}`); // Live-Log des Skripts
        } catch (e) {
          notifyError(e);
        } finally {
          setUpdating(null);
        }
      },
    });

  // Alle (bzw. alle eines Stacks) mit neuem Image in einem Job; der Agent bündelt je Compose-Projekt. Gestoppte bleiben gestoppt.
  const updateMany = (project: string | null) => {
    const scope = project === null ? containers : containers.filter((c) => projectOf(c) === project);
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
      confirmLabel: project === null ? t("containers.updateAll", { count: todo.length }) : t("containers.updateStack"),
      onConfirm: async () => {
        setUpdating(project === null ? ALL : `${STACK}${project}`);
        try {
          const job = await api.post<{ id: string; containers: string[] }>(`/api/hosts/${hostId}/containers/update-all`, { project });
          notifySuccess(t("containers.updateAllStarted", { count: job.containers.length }));
          navigate(`/jobs/${job.id}`); // Live-Log des Jobs
        } catch (e) {
          notifyError(e);
        } finally {
          setUpdating(null);
        }
      },
    });
  };
  const updatableCount = containers.filter((c) => c.updateAvailable).length;
  const updates = countUpdates(containers);

  const [sort, setSort] = useState<Exclude<SortKey, "image">>("state");
  const sorted = [...containers].sort((a, b) =>
    compare[sort](a, b) || (sort === "state" ? registryRank(a) - registryRank(b) : 0) || a.name.localeCompare(b.name));
  // Je Compose-Projekt ein Stack, ein Container ohne Compose ist ein Stack für sich; Reihenfolge nach dem ersten Container
  const stacks = containerStacks(sorted).filter((s) => !onlyOutdated || countUpdates(s.items) > 0);
  // Überbleibsel: nach Stack zusammen, sonst nach Name
  const cleanup = onlyOutdated ? [] : containers.filter((c) => c.cleanup)
    .sort((a, b) => (projectOf(a) ?? a.name).localeCompare(projectOf(b) ?? b.name) || a.name.localeCompare(b.name));
  const idleCleanup = cleanup.filter((c) => !isRunning(c));
  const cleanupButton = manager.active && idleCleanup.length > 1 && (
    <Button size="compact-xs" variant="light" color="red" leftSection={<IconTrash size={12} />} onClick={() => manager.remove(idleCleanup)}>
      {t("containers.cleanupAll", { count: idleCleanup.length })}
    </Button>
  );
  const live = containers.filter((c) => !c.cleanup);
  // Auf einen Blick: erst, was zu tun ist, dann der Rest
  const summary = [
    { color: "red", label: t("containers.sumTrouble", { count: live.filter(troubled).length }), show: live.some(troubled) },
    { color: "blue", label: t("containers.sumUpdates", { count: updates }), show: updates > 0 },
    { color: "teal", label: t("containers.sumCurrent"), show: updates === 0 && live.some((c) => c.checkedAt) },
    { color: "teal", label: t("containers.sumRunning", { count: live.filter(isRunning).length }), show: live.some(isRunning) },
    { color: "gray", label: t("containers.sumStopped", { count: live.filter((c) => !isRunning(c)).length }), show: live.some((c) => !isRunning(c)) },
    { color: "gray", label: t("containers.sumCleanup", { count: cleanup.length }), show: cleanup.length > 0 },
  ].filter((s) => s.show);
  const hostLink = hostId ? `/hosts/${hostId}?tab=containers` : null;

  const blockerHint = (c: ContainerItem, blocker: string) => blockerLong(blocker, serviceOf(c) ?? "", c.composeFiles?.split(",").join(", ") || "Compose");

  const note = (label: string, hint: string) => (
    <Tooltip label={hint} multiline w={300}>
      <Group gap={4} wrap="nowrap" c="dimmed" style={{ cursor: "help", minWidth: 0 }}>
        <IconInfoCircle size={14} style={{ flexShrink: 0 }} />
        <Text size="xs" truncate>{label}</Text>
      </Group>
    </Tooltip>
  );
  /** Letzte Spalte: Update-Knopf; lässt sich ein neues Image hier nicht (einzeln) einspielen, steht dort, warum. */
  const action = (c: ContainerItem) => isStackUpdate(c) ? note(t("containers.viaStack"), t("containers.viaStackHint"))
    : c.newImage && !c.recipe && blockerOf(c) ? note(blockerShort(blockerOf(c)!), blockerHint(c, blockerOf(c)!))
    : c.updateAvailable && (
    <Button size="compact-xs" variant="light" leftSection={c.baseImage ? <IconHammer size={12} /> : <IconDownload size={12} />}
      loading={updating === c.name} onClick={() => update(c)}>
      {c.baseImage ? t("containers.rebuild") : t("containers.update")}
    </Button>
  );

  /** Warum der Container zum Aufräumen gehört. */
  const reason = (c: ContainerItem) => c.cleanup && (
    <Tooltip label={blockerHint(c, c.cleanup)} multiline w={320}>
      <Badge size="sm" color="gray" style={{ cursor: "help" }}>{blockerShort(c.cleanup)}</Badge>
    </Tooltip>
  );
  const removeButton = (c: ContainerItem) => (
    <Tooltip label={t("manager.remove")}>
      <ActionIcon color="red" size="sm" aria-label={t("manager.removeTitle", { name: c.name })} onClick={() => manager.remove([c])}><IconTrash size={14} /></ActionIcon>
    </Tooltip>
  );

  const nameBlock = (c: ContainerItem) => (
    <>
      <Text size="sm" fw={600} style={{ overflowWrap: "anywhere" }}>{c.name}</Text>
      {c.cleanup
        ? projectOf(c) && <Text size="xs" c="dimmed">{t("containers.fromStack", { project: projectOf(c) })}</Text>
        : serviceOf(c) && serviceOf(c) !== c.name && <Text size="xs" c="dimmed">{t("containers.service", { service: serviceOf(c) })}</Text>}
    </>
  );
  const imageBlock = (c: ContainerItem) => (
    <>
      <Text size="xs" ff="monospace" style={{ overflowWrap: "anywhere" }}>{c.image}</Text>
      {c.baseImage && <Text size="xs" c="dimmed" style={{ overflowWrap: "anywhere" }}>{t("containers.base", { image: c.baseImage })}</Text>}
    </>
  );

  return (
    <Stack gap="sm">
      {hostId && (
        <Card>
          {host && hostLink && (
            <CardTitle icon={<IconServer size={18} />} description={[host.siteName, t("containers.stackCount", { count: containerStacks(containers).length })].filter(Boolean).join(" · ")}>
              <Anchor component={Link} to={hostLink} inherit c="inherit">{host.name}</Anchor>
            </CardTitle>
          )}
          <Group justify="space-between" gap="xs" wrap="wrap">
            <Stack gap={6}>
              <Group gap="xs" wrap="wrap">
                {summary.map((s) => <Badge key={s.label} size="sm" color={s.color}>{s.label}</Badge>)}
              </Group>
              <Text size="xs" c="dimmed">
                {tGlobal("security.freshness", { seen: formatRelative(seen), checked: formatRelative(checked) })}
              </Text>
            </Stack>
            {/* Karten-Aktionen (Styleguide 9: compact-xs light); "Alle aktualisieren" rechts außen */}
            <Group gap="xs" wrap="wrap">
              <Select size="xs" w={170} aria-label={t("containers.sortBy")} leftSection={<IconArrowsSort size={14} />} allowDeselect={false}
                value={sort} onChange={(v) => v && setSort(v as typeof sort)}
                data={(Object.keys(sortLabels) as (keyof typeof sortLabels)[]).filter((k) => k !== "cves" || showCves)
                  .map((k) => ({ value: k, label: t("containers.sortOption", { column: t(sortLabels[k]) }) }))} />
              {can.operate && <Button size="compact-xs" variant="light" leftSection={<IconRefresh size={12} />} loading={busy} onClick={() => void recheck()}>{tGlobal("security.recheck")}</Button>}
              {manager.toolbar}
              {canUpdate && updatableCount > 0 && (
                <Button size="compact-xs" variant="light" leftSection={<IconDownload size={12} />} loading={updating === ALL} onClick={() => updateMany(null)}>
                  {t("containers.updateAll", { count: updatableCount })}
                </Button>
              )}
            </Group>
          </Group>
          {can.operate && !isOn("AppUpdates") && updates > 0 && <Box mt="sm"><FeatureOffHint feature="AppUpdates" /></Box>}
          {/* Im Inventar steht der Hinweis einmal oben auf der Seite */}
          {!host && !isOn("ContainerChecks") && <Box mt="sm"><FeatureOffHint feature="ContainerChecks" /></Box>}
          {/* Gibt es etwas aufzuräumen, steht der Hinweis zur Freigabe dort, wo er gebraucht wird */}
          {cleanup.length === 0 && manager.hint}
        </Card>
      )}
      {stacks.map((stack) => (
        <StackCard key={stack.key} stack={stack} showCves={showCves} canUpdate={canUpdate} link={host ? hostLink : null}
          menu={manager.stackMenu(stack)} actionColumn={actionColumn}
          loading={updating === `${STACK}${stack.project}`} onUpdate={() => updateMany(stack.project)} onRecipe={updateViaRecipe}
          mobile={stack.items.map((c) => (
            <Group key={c.name} className="mobile-row" justify="space-between" align="flex-start" wrap="nowrap" gap="sm" style={{ cursor: "default" }}>
              <Stack gap={6} style={{ minWidth: 0, flex: 1 }}>
                <div>
                  {nameBlock(c)}
                  {imageBlock(c)}
                </div>
                <Group gap="xs" align="flex-start" wrap="wrap">
                  <StateCell c={c} />
                  <RegistryCell c={c} />
                  {showCves && <VulnCell c={c} onOpen={() => setVulnsOf(c.name)} />}
                </Group>
              </Stack>
              {actionColumn && <Group gap={6} wrap="nowrap" style={{ flexShrink: 0 }}>{canUpdate && action(c)}{manager.containerMenu(c)}</Group>}
            </Group>
          ))}>
          {stack.items.map((c) => (
            <Table.Tr key={c.name}>
              <Table.Td pl={STACK_INDENT}>{nameBlock(c)}</Table.Td>
              <Table.Td>{imageBlock(c)}</Table.Td>
              <Table.Td><StateCell c={c} /></Table.Td>
              <Table.Td><RegistryCell c={c} /></Table.Td>
              {showCves && <Table.Td><VulnCell c={c} onOpen={() => setVulnsOf(c.name)} /></Table.Td>}
              {actionColumn && (
                <Table.Td>
                  <Group gap={6} wrap="nowrap" justify="space-between">{canUpdate && action(c) || <span />}{manager.containerMenu(c)}</Group>
                </Table.Td>
              )}
            </Table.Tr>
          ))}
        </StackCard>
      ))}
      {cleanup.length > 0 && (
        <Card p={0}>
          <CardTitle inset icon={<IconEraser size={18} style={{ flexShrink: 0 }} opacity={0.7} />} badge={<Badge size="sm" color="gray">{cleanup.length}</Badge>}
            description={t("containers.cleanupText")}
            actions={cleanupButton && <Box visibleFrom="sm">{cleanupButton}</Box>}>
            {t("containers.cleanupTitle")}
          </CardTitle>
          {cleanupButton && <Box px="md" pb="sm" hiddenFrom="sm">{cleanupButton}</Box>}
          {manager.removeHint && <Box px="md" pb="sm">{manager.removeHint}</Box>}
          <ContainerRows showCves={showCves} actionColumn={actionColumn}
            mobile={cleanup.map((c) => (
              <Group key={c.name} className="mobile-row" justify="space-between" align="flex-start" wrap="nowrap" gap="sm" style={{ cursor: "default" }}>
                <Stack gap={6} style={{ minWidth: 0, flex: 1 }}>
                  <div>
                    {nameBlock(c)}
                    {imageBlock(c)}
                  </div>
                  <Group gap="xs" align="flex-start" wrap="wrap">
                    <StateCell c={c} />
                    {reason(c)}
                    {showCves && <VulnCell c={c} onOpen={() => setVulnsOf(c.name)} />}
                  </Group>
                </Stack>
                {manager.active && <Group gap={6} wrap="nowrap" style={{ flexShrink: 0 }}>{removeButton(c)}{manager.containerMenu(c)}</Group>}
              </Group>
            ))}>
            {cleanup.map((c) => (
              <Table.Tr key={c.name}>
                <Table.Td pl={STACK_INDENT}>{nameBlock(c)}</Table.Td>
                <Table.Td>{imageBlock(c)}</Table.Td>
                <Table.Td><StateCell c={c} /></Table.Td>
                <Table.Td>{reason(c)}</Table.Td>
                {showCves && <Table.Td><VulnCell c={c} onOpen={() => setVulnsOf(c.name)} /></Table.Td>}
                {actionColumn && (
                  <Table.Td>{manager.active && <Group gap={6} wrap="nowrap" justify="flex-end">{removeButton(c)}{manager.containerMenu(c)}</Group>}</Table.Td>
                )}
              </Table.Tr>
            ))}
          </ContainerRows>
        </Card>
      )}
      {hostId && <ContainerVulnModal hostId={hostId} name={vulnsOf} onClose={() => setVulnsOf(null)} />}
      {manager.dialogs}
    </Stack>
  );
}
