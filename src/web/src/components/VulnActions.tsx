import { useCallback, useEffect, useState } from "react";
import { Link } from "react-router";
import { Alert, Anchor, Badge, Button, Card, Code, Group, Modal, Select, SimpleGrid, Stack, Table, Text, Textarea, Tooltip } from "@mantine/core";
import { IconBulb, IconExternalLink, IconEyeOff, IconServer, IconShieldCheck, IconShieldSearch, IconX } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative } from "../api";
import { useCan } from "../App";
import { blockerLong, blockerShort } from "../containers";
import { t as tGlobal } from "../i18n";
import { CardTitle, notifyError, notifySuccess } from "./ui";

/** Was sich gegen eine Lücke gerade tun lässt. Teilt der Server ein (VulnState), hier wird nur angezeigt. */
export type VulnState = "Fixable" | "NoFix" | "NotRelevant";

/** Ein Container, dessen Image diese Luecke hat (der Host selbst kann sauber sein). */
export interface VulnContainer {
  hostId: string;
  hostName: string;
  name: string;
  image: string;
  package: string | null;
  /** neueres Image liegt bereit und lässt sich hier einspielen */
  update: boolean;
  acknowledged?: boolean;
  /** läuft er? Nur dann ist die Lücke gerade angreifbar */
  running?: boolean;
  /** Überbleibsel: entfernen statt aktualisieren */
  cleanup?: string | null;
  /** neueres Image da, aber nicht von hier aus einspielbar */
  blocker?: string | null;
  stoppedAt?: string | null;
  /** das Update kommt über Portainer: dieser Stack wird dafür als Ganzes neu ausgerollt */
  stack?: string | null;
  state?: VulnState;
}

/** Für das Image gibt es etwas Neueres, ob es sich nun von hier einspielen lässt oder nicht. */
export const hasNewImage = (c: VulnContainer) => c.update || (!c.cleanup && !!c.blocker);

/** Was bei einem betroffenen Container hilft, in ein paar Worten: überall derselbe Text. */
export const containerRemedy = (c: VulnContainer) =>
  c.cleanup ? tGlobal("containers.cleanupTitle")
    : c.update ? tGlobal("cveLookup.imageUpdate")
    : c.blocker ? `${tGlobal("cveLookup.imageUpdate")} · ${blockerShort(c.blocker)}`
    : tGlobal("cveLookup.imageLatest");

/** Rot drängt nur, wo sich etwas tun lässt; ohne Fix orange; was nicht relevant oder akzeptiert ist, bleibt grau. */
export const urgencyColor = (items: { state?: VulnState; acknowledged?: boolean }[]) => {
  const open = items.filter((x) => !x.acknowledged);
  return open.some((x) => (x.state ?? "Fixable") === "Fixable") ? "red" : open.some((x) => x.state === "NoFix") ? "orange" : "gray";
};

/** Läuft der Container? Ältere Server (geteilte Sites) melden es nicht: dann gilt er als laufend, damit nichts untergeht. */
export const isActive = (c: VulnContainer) => c.running !== false;

export interface VulnHost {
  hostId: string;
  hostName: string;
  fix: string | null;
  package: string | null;
  acknowledged?: boolean;
  /** veröffentlichte Version mit Fix, die der Host noch nicht als Update meldet */
  fixedIn?: string | null;
  state?: VulnState;
  /** OSV-Ökosystem, z. B. "Debian:13" */
  distribution?: string | null;
}

/** Begründung der Distribution zu einer Lücke, im Wortlaut (englisch). */
export interface DistroNote {
  source: string;
  url: string;
  text: string | null;
  mitigation: string | null;
  entries: { release: string; package: string; state: string; reason: string | null }[];
}

/** "Debian:13" → "Debian 13" */
const distroName = (ecosystem: string | null | undefined) => ecosystem?.replace(":", " ") ?? tGlobal("vulns.theDistribution");

/** Was ohne Update dasteht: Fix veröffentlicht, noch keiner da oder laut Distribution nicht relevant. */
export const openStateKey = (state: VulnState | undefined, published: boolean) => (published ? "Published" : state === "NotRelevant" ? "NotRelevant" : "NoFix");

/** Stand ohne Update als Badge, mit der Erklärung im Tooltip. */
export function StateBadge({ state, published = false, hint }: { state: VulnState | undefined; published?: boolean; hint: string }) {
  const { t } = useTranslation();
  const key = openStateKey(state, published);
  return (
    <Tooltip label={hint} multiline w={300}>
      <Badge size="sm" color={key === "NotRelevant" ? "gray" : "orange"} style={{ cursor: "help", minWidth: "max-content" }}>{t(`vulns.state.${key}`)}</Badge>
    </Tooltip>
  );
}

export interface VulnAck {
  id: number;
  cve: string;
  hostId: string | null;
  hostName: string | null;
  note: string | null;
  createdBy: string;
  createdAt: string;
  expiresAt: string | null;
  /** endet von selbst, sobald es einen Fix gibt */
  untilFix?: boolean;
}

type Verdict = "Resolved" | "FalsePositive" | "UpdateAvailable" | "FixPublished" | "NoFixYet" | "Unknown";

interface FixCheck {
  hostId: string;
  hostName: string;
  package: string | null;
  installed: string | null;
  fixedIn: string | null;
  distribution: string | null;
  verdict: Verdict;
  scanStarted: boolean;
  /** laut Distribution bei diesem Paket nicht relevant */
  notRelevant?: boolean;
}

const verdictColor: Record<Verdict, string> = { Resolved: "teal", FalsePositive: "teal", UpdateAvailable: "teal", FixPublished: "orange", NoFixYet: "orange", Unknown: "gray" };

/** Hosts, für die eine Freigabe gilt: betroffene Hosts und die, auf denen ein betroffener Container läuft. */
function ackTargets(hosts: VulnHost[], containers: VulnContainer[]): { hostId: string; hostName: string; fixable: boolean }[] {
  const counting = hosts.length > 0 || containers.some(isActive) ? containers.filter(isActive) : containers;
  const all = [
    ...hosts.map((h) => ({ hostId: h.hostId, hostName: h.hostName, fixable: !!h.fix || !!h.fixedIn })),
    ...counting.map((c) => ({ hostId: c.hostId, hostName: c.hostName, fixable: hasNewImage(c) && c.state !== "NotRelevant" })),
  ];
  return all.filter((h, i) => all.findIndex((x) => x.hostId === h.hostId) === i)
    .map((h) => ({ ...h, fixable: all.some((x) => x.hostId === h.hostId && x.fixable) }));
}

/**
 * Lücke akzeptieren: für einen Host, alle betroffenen Hosts oder überall (auch künftige Hosts), dauerhaft, befristet oder bis es
 * einen Fix gibt. Letzteres ist die Vorgabe, solange nirgends etwas hilft.
 */
export function AckModal({ cve, hosts, containers = [], untilFix = false, opened, onClose, onDone }: {
  cve: string; hosts: VulnHost[]; containers?: VulnContainer[]; untilFix?: boolean; opened: boolean; onClose: () => void; onDone: () => void;
}) {
  const { t } = useTranslation();
  const unique = ackTargets(hosts, containers);
  const waiting = unique.some((h) => !h.fixable);
  const [scope, setScope] = useState("affected");
  const [days, setDays] = useState("90");
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (opened) {
      setScope(unique.length === 1 ? unique[0].hostId : "affected");
      setDays(unique.length > 0 && (untilFix ? waiting : unique.every((h) => !h.fixable)) ? "fix" : "90");
      setNote("");
    }
  }, [opened, cve, untilFix]);

  const save = async () => {
    setBusy(true);
    try {
      const targets: (string | null)[] = scope === "affected" ? unique.map((h) => h.hostId) : scope === "all" ? [null] : [scope];
      for (const hostId of targets) {
        await api.post("/api/vulnerabilities/acks", {
          cve, hostId, note: note.trim() || null, days: days === "0" || days === "fix" ? null : Number(days), untilFix: days === "fix",
        });
      }
      notifySuccess(t("vulns.acked"));
      onDone();
      onClose();
    } catch (e) {
      notifyError(e);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened={opened} onClose={onClose} title={<Text fw={800}>{t("vulns.ackTitle", { cve })}</Text>} size="md">
      <Stack gap="md">
        <Text size="sm" c="dimmed">{t("vulns.ackText")}</Text>
        <Select
          label={t("vulns.scope")}
          value={scope}
          onChange={(v) => setScope(v ?? "affected")}
          allowDeselect={false}
          data={[
            ...(unique.length > 1 ? [{ value: "affected", label: t("vulns.scopeAffected", { count: unique.length }) }] : []),
            ...unique.map((h) => ({ value: h.hostId, label: t("vulns.scopeHost", { host: h.hostName }) })),
            { value: "all", label: t("vulns.scopeAll") },
          ]}
        />
        <div>
          <Select
            label={t("vulns.duration")}
            value={days}
            onChange={(v) => setDays(v ?? "90")}
            allowDeselect={false}
            data={[
              ...(waiting ? [{ value: "fix", label: t("vulns.untilFix") }] : []),
              { value: "30", label: t("vulns.days", { count: 30 }) },
              { value: "90", label: t("vulns.days", { count: 90 }) },
              { value: "365", label: t("vulns.year") },
              { value: "0", label: t("vulns.forever") },
            ]}
          />
          <Text size="xs" c="dimmed" mt={4}>
            {days !== "fix" ? t("vulns.durationHint") : unique.some((h) => h.fixable) ? t("vulns.untilFixPartly") : t("vulns.untilFixHint")}
          </Text>
        </div>
        <Textarea label={t("vulns.note")} placeholder={t("vulns.notePlaceholder")} value={note} onChange={(e) => setNote(e.currentTarget.value)} maxLength={500} autosize minRows={2} />
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>{t("common.cancel")}</Button>
          <Button variant="gradient" className="gradient-button" leftSection={<IconEyeOff size={16} />} loading={busy} onClick={() => void save()}>{t("vulns.ack")}</Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/** So viele Hosts nennt ein Ergebnis gleich, der Rest klappt auf. */
const SHOWN_HOSTS = 8;

/** Ergebnisse von "Prüfen, ob behebbar" zusammenfassen: dasselbe Paket mit demselben Ergebnis ist ein Eintrag mit allen Hosts. */
function groupChecks(results: FixCheck[]): FixCheck[][] {
  const groups = new Map<string, FixCheck[]>();
  for (const r of results) {
    const key = [r.verdict, !!r.notRelevant, r.package, r.installed, r.fixedIn, r.distribution].join("|");
    groups.set(key, [...(groups.get(key) ?? []), r]);
  }
  return [...groups.values()].sort((a, b) => b.length - a.length);
}

/** Ein Ergebnis von "Prüfen, ob behebbar" in Klartext, für alle Hosts, auf die es zutrifft. */
function CheckResult({ group }: { group: FixCheck[] }) {
  const { t } = useTranslation();
  const [all, setAll] = useState(false);
  const r = group[0];
  const hosts = group.filter((x, i) => group.findIndex((y) => y.hostId === x.hostId) === i);
  const scans = hosts.filter((x) => x.scanStarted).length;
  const verdict = r.notRelevant ? "NotRelevant" : r.verdict;
  const vars = { package: r.package ?? "?", installed: r.installed ?? "?", fixedIn: r.fixedIn ?? "?", distribution: distroName(r.distribution) };
  return (
    <div>
      <Group gap="xs">
        <Badge size="sm" color={r.notRelevant ? "gray" : verdictColor[r.verdict]}>{t(`vulns.verdict.${verdict}`)}</Badge>
        <Text size="sm" fw={600}>{t("vulns.onHosts", { count: hosts.length })}</Text>
        {r.package && <Code>{r.package} {r.installed}</Code>}
      </Group>
      <Text size="sm" mt={4}>{t(`vulns.explain.${verdict}`, vars)}</Text>
      {scans > 0 && <Text size="xs" c="dimmed">{t("vulns.scanStarted", { count: scans })}</Text>}
      <Group gap="xs" mt={4}>
        {(all ? hosts : hosts.slice(0, SHOWN_HOSTS)).map((h) => (
          <Anchor key={h.hostId} component={Link} to={`/hosts/${h.hostId}`} size="xs">{h.hostName}</Anchor>
        ))}
        {hosts.length > SHOWN_HOSTS && (
          <Anchor component="button" type="button" size="xs" c="dimmed" onClick={() => setAll(!all)}>
            {all ? t("cveLookup.less") : t("vulns.moreHosts", { count: hosts.length - SHOWN_HOSTS })}
          </Anchor>
        )}
      </Group>
    </div>
  );
}

/** Überschrift und Text eines Schritts in „Das hilft jetzt“. */
function Step({ title, children }: { title: string; children: React.ReactNode }) {
  return (
    <div>
      <Text size="sm" fw={600}>{title}</Text>
      <Text size="sm" c="dimmed" component="div" style={{ whiteSpace: "pre-line", overflowWrap: "anywhere" }}>{children}</Text>
    </div>
  );
}

/** Warum es kein Update gibt und was bis dahin hilft. Erscheint nur, solange etwas Offenes ohne Update dasteht. */
function Advice({ isKev, hosts, containers, notes, onAccept }: {
  isKev: boolean; hosts: VulnHost[]; containers: VulnContainer[]; notes: DistroNote[]; onAccept?: () => void;
}) {
  const { t } = useTranslation();
  const published = hosts.find((h) => h.fixedIn);
  const waiting = [...hosts, ...containers].filter((x) => x.state === "NoFix");
  const noFix = waiting.length > 0;
  const packages = waiting.map((x) => x.package?.split(" ")[0]).filter((p, i, a): p is string => !!p && a.indexOf(p) === i);
  return (
    <Card>
      <CardTitle icon={<IconBulb size={18} />}>{t(noFix ? "vulns.advice.titleNoFix" : published ? "vulns.advice.titlePublished" : "vulns.advice.titleNotRelevant")}</CardTitle>
      <SimpleGrid cols={{ base: 1, md: notes.length > 0 ? 2 : 1 }} spacing="md">
        {notes.length > 0 && (
          <Stack gap="sm">
            {notes.map((n) => (
              <div key={n.source}>
                <Step title={t("vulns.advice.reason", { source: n.source })}>
                  {n.text}
                  {n.entries.map((e) => (
                    <div key={`${e.release}-${e.package}`}>
                      {e.release} · {e.package}: {t(`vulns.distroState.${e.state}`, { defaultValue: e.state })}{e.reason ? ` (${e.reason})` : ""}
                    </div>
                  ))}
                </Step>
                <Anchor href={n.url} target="_blank" rel="noreferrer" size="sm" display="inline-flex" style={{ alignItems: "center", gap: 4 }}>
                  {t("vulns.advice.tracker", { source: n.source })}<IconExternalLink size={14} />
                </Anchor>
              </div>
            ))}
          </Stack>
        )}
        <Stack gap="sm">
          {published && (
            <Step title={t("vulns.advice.published")}>{t("vulns.advice.publishedText", { distribution: distroName(published.distribution), fixedIn: published.fixedIn })}</Step>
          )}
          {notes.filter((n) => n.mitigation).map((n) => (
            <Step key={n.source} title={t("vulns.advice.mitigation", { source: n.source })}>{n.mitigation}</Step>
          ))}
          {noFix && <Step title={t("vulns.advice.limit")}>{t("vulns.advice.limitText", { packages: packages.slice(0, 3).join(", ") })}</Step>}
          {containers.some((c) => c.state === "NoFix") && <Step title={t("vulns.advice.image")}>{t("vulns.advice.imageText")}</Step>}
          {!noFix && !published && <Step title={t("vulns.advice.nothing")}>{t("vulns.advice.nothingText")}</Step>}
          {onAccept && (
            <div>
              <Step title={t("vulns.advice.accept")}>{t("vulns.advice.acceptText")}{isKev && ` ${t("vulns.advice.kevWatch")}`}</Step>
              <Button mt="xs" size="compact-xs" variant="light" leftSection={<IconEyeOff size={14} />} onClick={onAccept}>{t("vulns.ack")}…</Button>
            </div>
          )}
        </Stack>
      </SimpleGrid>
    </Card>
  );
}

/** Zwischenüberschrift in einer Karte ohne Innenabstand. */
function SectionLabel({ pt, children }: { pt: boolean; children: React.ReactNode }) {
  return <Text size="xs" fw={700} tt="uppercase" style={{ letterSpacing: 0.6 }} c="dimmed" px="md" pt={pt ? "sm" : 0} pb={4}>{children}</Text>;
}

/** Was bei einem betroffenen Container hilft: neueres Image, entfernen oder (noch) nichts; dazu das Paket. */
function ContainerState({ c }: { c: VulnContainer }) {
  const { t } = useTranslation();
  const reason = c.cleanup ?? c.blocker;
  return (
    <Group gap="xs" wrap="nowrap">
      {reason ? (
        <Tooltip label={c.cleanup ? blockerShort(reason) : blockerLong(reason)} multiline maw={300}>
          <Badge size="sm" color="gray" style={{ cursor: "help", minWidth: "max-content" }}>
            {containerRemedy(c)}
          </Badge>
        </Tooltip>
      ) : (
        <Tooltip label={t("cveLookup.viaStack", { stack: c.stack })} disabled={!c.stack} multiline maw={300}>
          <Badge size="sm" color={c.update ? "blue" : "gray"} style={{ minWidth: "max-content" }}>{containerRemedy(c)}</Badge>
        </Tooltip>
      )}
      {c.state === "NotRelevant" && <StateBadge state={c.state} hint={t("vulns.stateHint.NotRelevant")} />}
      <Text size="sm" ff="monospace" lineClamp={1}>{c.package}</Text>
    </Group>
  );
}

/** Betroffene Container als Tabelle; gestoppte zurückgenommen und mit dem Zeitpunkt, seit dem sie stehen. */
function VulnContainerTable({ containers }: { containers: VulnContainer[] }) {
  const { t } = useTranslation();
  return (
    <Table.ScrollContainer minWidth={600}>
      <Table layout="fixed">
        {/* feste Breiten, damit laufende und gestoppte Container untereinander fluchten */}
        <colgroup>
          <col style={{ width: "34%" }} />
          <col style={{ width: "22%" }} />
          <col />
        </colgroup>
        <Table.Thead>
          <Table.Tr>
            <Table.Th>{t("cveLookup.container")}</Table.Th>
            <Table.Th>{t("cveLookup.host")}</Table.Th>
            <Table.Th>{t("cveLookup.state")}</Table.Th>
          </Table.Tr>
        </Table.Thead>
        <Table.Tbody>
          {containers.map((c) => (
            <Table.Tr key={`${c.hostId}-${c.name}-${c.package}`} style={c.acknowledged || !isActive(c) ? { opacity: 0.6 } : undefined}>
              <Table.Td>
                <Anchor component={Link} to={`/hosts/${c.hostId}?tab=containers`} fw={600} size="sm">{c.name}</Anchor>
                <Text size="xs" c="dimmed" ff="monospace" lineClamp={1}>{c.image}</Text>
                {!isActive(c) && <Text size="xs" c="dimmed">{c.stoppedAt ? t("cveLookup.stoppedSince", { when: formatRelative(c.stoppedAt) }) : t("cveLookup.stopped")}</Text>}
              </Table.Td>
              <Table.Td><Anchor component={Link} to={`/hosts/${c.hostId}`} size="sm">{c.hostName}</Anchor></Table.Td>
              <Table.Td><ContainerState c={c} /></Table.Td>
            </Table.Tr>
          ))}
        </Table.Tbody>
      </Table>
    </Table.ScrollContainer>
  );
}

/** "Deine Hosts" auf der CVE-Seite: betroffene Hosts, Prüfen-ob-behebbar, akzeptieren und Freigaben. */
export function VulnHostsPanel({ cve, isKev = false, hosts, containers = [], notes = [], autoCheck, onChanged }: {
  cve: string;
  isKev?: boolean;
  hosts: VulnHost[];
  containers?: VulnContainer[];
  notes?: DistroNote[];
  autoCheck?: boolean;
  onChanged: () => void;
}) {
  const { t } = useTranslation();
  const can = useCan();
  const [acks, setAcks] = useState<VulnAck[]>([]);
  const [checking, setChecking] = useState(false);
  const [results, setResults] = useState<FixCheck[] | null>(null);
  const [ackOpen, setAckOpen] = useState<"fix" | "any" | null>(null);
  const noFix = hosts.some((h) => !h.fix);
  // Nur was läuft, ist ein Befund; gestoppte Container stehen getrennt darunter
  const active = containers.filter(isActive);
  const idle = containers.filter((c) => !isActive(c));
  const affected = hosts.length + active.length;
  // Was offen ist und wofür es kein Update gibt: Dafür steht oben, was bis dahin hilft
  const openHosts = hosts.filter((h) => !h.fix && !h.acknowledged);
  const openContainers = active.filter((c) => !c.acknowledged && c.state !== "Fixable");
  // Akzeptieren steht dann oben beim Rat, nicht noch einmal in der Karte darunter
  const adviseAccept = can.operate && [...openHosts, ...openContainers].some((x) => x.state !== "Fixable");

  const loadAcks = useCallback(() => {
    api.get<VulnAck[]>(`/api/vulnerabilities/acks?cve=${encodeURIComponent(cve)}`).then(setAcks).catch(() => setAcks([]));
  }, [cve]);
  useEffect(loadAcks, [loadAcks]);

  const check = useCallback(async () => {
    setChecking(true);
    try {
      setResults(await api.post<FixCheck[]>(`/api/vulnerabilities/${encodeURIComponent(cve)}/check`));
      onChanged();
    } catch (e) {
      notifyError(e);
    } finally {
      setChecking(false);
    }
  }, [cve, onChanged]);

  useEffect(() => {
    if (autoCheck && can.operate && noFix) void check();
    // nur beim Öffnen mit ?check=1
  }, [autoCheck, cve]);

  /** Gibt es überall, wo die Freigabe galt, inzwischen einen Fix? Dann ist die Lücke dort wieder offen. */
  const ended = (a: VulnAck) => {
    const targets = ackTargets(hosts, containers).filter((h) => a.hostId === null || a.hostId === h.hostId);
    return targets.length > 0 && targets.every((h) => h.fixable);
  };

  const unack = async (id: number) => {
    try {
      await api.delete(`/api/vulnerabilities/acks/${id}`);
      loadAcks();
      onChanged();
    } catch (e) {
      notifyError(e);
    }
  };

  return (
    <>
    {openHosts.length + openContainers.length > 0 && (
      <Advice isKev={isKev} hosts={openHosts} containers={openContainers} notes={notes} onAccept={adviseAccept ? () => setAckOpen("fix") : undefined} />
    )}
    <Card p={0}>
      <CardTitle
        inset
        icon={<IconServer size={18} />}
        badge={<Badge size="sm" color={affected ? urgencyColor([...hosts, ...active]) : "teal"}>{affected}</Badge>}
        actions={can.operate && affected > 0 && (
          <>
            {noFix && (
              <Tooltip label={t("vulns.checkHint")} multiline w={300}>
                <Button size="compact-xs" variant="light" leftSection={<IconShieldSearch size={14} />} loading={checking} onClick={() => void check()}>
                  {t("vulns.check")}
                </Button>
              </Tooltip>
            )}
            {!adviseAccept && (
              <Button size="compact-xs" variant="light" leftSection={<IconEyeOff size={14} />} onClick={() => setAckOpen("any")}>{t("vulns.ack")}…</Button>
            )}
          </>
        )}
      >
        {t("cveLookup.yourHosts")}
      </CardTitle>

      {results && (
        <Alert mx="md" mb="sm" color={results.every((r) => r.verdict === "Resolved" || r.verdict === "FalsePositive" || r.verdict === "UpdateAvailable") ? "teal" : "blue"} icon={<IconShieldSearch size={18} />}
          title={t("vulns.checkTitle")} withCloseButton onClose={() => setResults(null)}>
          <Stack gap="sm">
            {results.length === 0 ? <Text size="sm">{t("vulns.checkNothing")}</Text> : groupChecks(results).map((g, i) => <CheckResult key={i} group={g} />)}
          </Stack>
        </Alert>
      )}

      {acks.length > 0 && (
        <Stack gap="xs" px="md" pb="sm">
          {acks.map((a) => (
            <Group key={a.id} gap="sm" wrap="nowrap" justify="space-between" className="ack-row">
              <Group gap={6} wrap="nowrap" style={{ minWidth: 0 }}>
                <IconEyeOff size={16} color="var(--mantine-color-dimmed)" style={{ flexShrink: 0 }} />
                <div style={{ minWidth: 0 }}>
                  <Text size="sm">
                    {t("vulns.ackedFor", { scope: a.hostName ?? t("vulns.allHosts") })}
                    {" · "}
                    {a.expiresAt ? t("vulns.until", { date: formatDateTime(a.expiresAt).split(",")[0] }) : a.untilFix ? t(ended(a) ? "vulns.untilFixEnded" : "vulns.untilFix") : t("vulns.forever")}
                  </Text>
                  <Text size="xs" c="dimmed" truncate>
                    {a.createdBy}, {formatDateTime(a.createdAt)}{a.note ? ` – ${a.note}` : ""}
                  </Text>
                </div>
              </Group>
              {can.operate && (
                <Button size="compact-xs" variant="light" color="gray" leftSection={<IconX size={12} />} onClick={() => void unack(a.id)}>{t("vulns.unack")}</Button>
              )}
            </Group>
          ))}
        </Stack>
      )}

      {affected === 0 ? (
        <Group px="md" pb="md" gap={6} wrap="nowrap" align="flex-start">
          <IconShieldCheck size={18} color="var(--mantine-color-teal-6)" style={{ flexShrink: 0 }} />
          <Text size="sm" c="dimmed">{idle.length > 0 ? t("cveLookup.idleOnly") : t("cveLookup.noHosts")}</Text>
        </Group>
      ) : hosts.length === 0 ? null : (
        <Table.ScrollContainer minWidth={600}>
          <Table>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t("cveLookup.host")}</Table.Th>
                <Table.Th>{t("cveLookup.state")}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {hosts.map((h) => (
                <Table.Tr key={`${h.hostId}-${h.fix ?? h.package}`} style={h.acknowledged ? { opacity: 0.6 } : undefined}>
                  <Table.Td>
                    <Group gap="xs" wrap="nowrap">
                      <Anchor component={Link} to={`/hosts/${h.hostId}`} fw={600} size="sm">{h.hostName}</Anchor>
                      {h.acknowledged && <Badge size="sm" variant="outline" color="gray" leftSection={<IconEyeOff size={10} />}>{t("vulns.acknowledged")}</Badge>}
                    </Group>
                  </Table.Td>
                  <Table.Td>
                    {h.fix ? (
                      <Group gap="xs" wrap="nowrap">
                        <Badge size="sm" color="teal">{t("security.fixAvailable")}</Badge>
                        <Text size="sm" lineClamp={1}>{h.fix}</Text>
                      </Group>
                    ) : (
                      <Group gap="xs" wrap="nowrap">
                        <StateBadge state={h.state} published={!!h.fixedIn}
                          hint={t(`vulns.stateHint.${openStateKey(h.state, !!h.fixedIn)}`, { distribution: distroName(h.distribution), package: h.package?.split(" ")[0], fixedIn: h.fixedIn })} />
                        <Text size="sm" ff="monospace">{h.package}</Text>
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}

      {active.length > 0 && (
        <>
          <SectionLabel pt={hosts.length > 0}>{t("cveLookup.containers")}</SectionLabel>
          <Text size="xs" c="dimmed" px="md" pb="xs">{t("cveLookup.containersHint")}</Text>
          <VulnContainerTable containers={active} />
          <Text size="xs" c="dimmed" px="md" pt={6} pb="md">
            {active.some((c) => c.update) ? t("cveLookup.containersFix") : active.some(hasNewImage) ? t("cveLookup.containersBlocked") : t("cveLookup.containersNoFix")}
          </Text>
        </>
      )}

      {idle.length > 0 && (
        <>
          <SectionLabel pt={hosts.length > 0 && active.length === 0}>{t("cveLookup.idleTitle")}</SectionLabel>
          <Text size="xs" c="dimmed" px="md" pb="xs">{t("cveLookup.idleHint")}</Text>
          <VulnContainerTable containers={idle} />
        </>
      )}

      <AckModal cve={cve} hosts={hosts} containers={containers} untilFix={ackOpen === "fix"} opened={ackOpen !== null} onClose={() => setAckOpen(null)} onDone={() => { loadAcks(); onChanged(); }} />
    </Card>
    </>
  );
}
