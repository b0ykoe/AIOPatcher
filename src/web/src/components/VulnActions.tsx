import { useCallback, useEffect, useState } from "react";
import { Link } from "react-router";
import { Alert, Anchor, Badge, Button, Card, Code, Group, Modal, SegmentedControl, Select, Stack, Table, Text, Textarea, Tooltip } from "@mantine/core";
import { IconEyeOff, IconInfoCircle, IconServer, IconShieldCheck, IconShieldSearch, IconX } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative } from "../api";
import { useCan } from "../App";
import { blockerLong, blockerShort } from "../containers";
import { t as tGlobal } from "../i18n";
import { CardTitle, notifyError, notifySuccess } from "./ui";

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
}

/** Für das Image gibt es etwas Neueres, ob es sich nun von hier einspielen lässt oder nicht. */
export const hasNewImage = (c: VulnContainer) => c.update || (!c.cleanup && !!c.blocker);

/** Was bei einem betroffenen Container hilft, in ein paar Worten: überall derselbe Text. */
export const containerRemedy = (c: VulnContainer) =>
  c.cleanup ? tGlobal("containers.cleanupTitle")
    : c.update ? tGlobal("cveLookup.imageUpdate")
    : c.blocker ? `${tGlobal("cveLookup.imageUpdate")} · ${blockerShort(c.blocker)}`
    : tGlobal("cveLookup.imageLatest");

/** Läuft der Container? Ältere Server (geteilte Sites) melden es nicht: dann gilt er als laufend, damit nichts untergeht. */
export const isActive = (c: VulnContainer) => c.running !== false;

export interface VulnHost {
  hostId: string;
  hostName: string;
  fix: string | null;
  package: string | null;
  acknowledged?: boolean;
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
}

const verdictColor: Record<Verdict, string> = { Resolved: "teal", FalsePositive: "teal", UpdateAvailable: "teal", FixPublished: "orange", NoFixYet: "gray", Unknown: "gray" };

/** Lücke akzeptieren: für einen Host, alle betroffenen Hosts oder überall (auch künftige Hosts), dauerhaft oder befristet. */
export function AckModal({ cve, hosts, opened, onClose, onDone }: { cve: string; hosts: VulnHost[]; opened: boolean; onClose: () => void; onDone: () => void }) {
  const { t } = useTranslation();
  const unique = hosts.filter((h, i, a) => a.findIndex((x) => x.hostId === h.hostId) === i);
  const [scope, setScope] = useState("affected");
  const [days, setDays] = useState("90");
  const [note, setNote] = useState("");
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (opened) {
      setScope(unique.length === 1 ? unique[0].hostId : "affected");
      setNote("");
    }
  }, [opened, cve]);

  const save = async () => {
    setBusy(true);
    try {
      const targets: (string | null)[] = scope === "affected" ? unique.map((h) => h.hostId) : scope === "all" ? [null] : [scope];
      for (const hostId of targets) {
        await api.post("/api/vulnerabilities/acks", { cve, hostId, note: note.trim() || null, days: days === "0" ? null : Number(days) });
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
          <Text size="sm" fw={500} mb={4}>{t("vulns.duration")}</Text>
          <SegmentedControl
            fullWidth
            value={days}
            onChange={setDays}
            data={[
              { value: "30", label: t("vulns.days", { count: 30 }) },
              { value: "90", label: t("vulns.days", { count: 90 }) },
              { value: "365", label: t("vulns.year") },
              { value: "0", label: t("vulns.forever") },
            ]}
          />
          <Text size="xs" c="dimmed" mt={4}>{t("vulns.durationHint")}</Text>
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

/** Ergebnis von "Prüfen, ob behebbar" in Klartext. */
function CheckResult({ r }: { r: FixCheck }) {
  const { t } = useTranslation();
  const vars = { host: r.hostName, package: r.package ?? "?", installed: r.installed ?? "?", fixedIn: r.fixedIn ?? "?", distribution: r.distribution ?? "?" };
  return (
    <Group gap="sm" wrap="nowrap" align="flex-start">
      <Badge size="sm" color={verdictColor[r.verdict]} style={{ flexShrink: 0 }} mt={2}>{t(`vulns.verdict.${r.verdict}`)}</Badge>
      <div>
        <Text size="sm">
          <Anchor component={Link} to={`/hosts/${r.hostId}`} size="sm" fw={600}>{r.hostName}</Anchor>
          {r.package && <> · <Code>{r.package} {r.installed}</Code></>}
        </Text>
        <Text size="sm" c="dimmed">{t(`vulns.explain.${r.verdict}`, vars)}</Text>
        {r.scanStarted && <Text size="xs" c="dimmed">{t("vulns.scanStarted")}</Text>}
      </div>
    </Group>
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
export function VulnHostsPanel({ cve, hosts, containers = [], autoCheck, onChanged }: {
  cve: string;
  hosts: VulnHost[];
  containers?: VulnContainer[];
  autoCheck?: boolean;
  onChanged: () => void;
}) {
  const { t } = useTranslation();
  const can = useCan();
  const [acks, setAcks] = useState<VulnAck[]>([]);
  const [checking, setChecking] = useState(false);
  const [results, setResults] = useState<FixCheck[] | null>(null);
  const [ackOpen, setAckOpen] = useState(false);
  const noFix = hosts.some((h) => !h.fix);
  // Nur was läuft, ist ein Befund; gestoppte Container stehen getrennt darunter
  const active = containers.filter(isActive);
  const idle = containers.filter((c) => !isActive(c));
  const affected = hosts.length + active.length;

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
    <Card p={0}>
      <CardTitle
        inset
        icon={<IconServer size={18} />}
        badge={<Badge size="sm" color={affected ? "red" : "teal"}>{affected}</Badge>}
        actions={can.operate && hosts.length > 0 && (
          <>
            {noFix && (
              <Tooltip label={t("vulns.checkHint")} multiline w={300}>
                <Button size="compact-xs" variant="light" leftSection={<IconShieldSearch size={14} />} loading={checking} onClick={() => void check()}>
                  {t("vulns.check")}
                </Button>
              </Tooltip>
            )}
            <Button size="compact-xs" variant="light" leftSection={<IconEyeOff size={14} />} onClick={() => setAckOpen(true)}>{t("vulns.ack")}…</Button>
          </>
        )}
      >
        {t("cveLookup.yourHosts")}
      </CardTitle>

      {results && (
        <Alert mx="md" mb="sm" color={results.every((r) => r.verdict === "Resolved" || r.verdict === "FalsePositive" || r.verdict === "UpdateAvailable") ? "teal" : "blue"} icon={<IconShieldSearch size={18} />}
          title={t("vulns.checkTitle")} withCloseButton onClose={() => setResults(null)}>
          <Stack gap="sm">
            {results.length === 0 ? <Text size="sm">{t("vulns.checkNothing")}</Text> : results.map((r, i) => <CheckResult key={i} r={r} />)}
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
                    {a.expiresAt ? t("vulns.until", { date: formatDateTime(a.expiresAt).split(",")[0] }) : t("vulns.forever")}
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
                        <Badge size="sm" color="gray">{t("security.noFix")}</Badge>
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

      {noFix && !results && (
        <Group px="md" pb="md" gap={6} wrap="nowrap" align="flex-start">
          <IconInfoCircle size={16} color="var(--mantine-color-dimmed)" style={{ flexShrink: 0, marginTop: 2 }} />
          <Text size="xs" c="dimmed">{t("vulns.noFixSteps")}</Text>
        </Group>
      )}

      <AckModal cve={cve} hosts={hosts} opened={ackOpen} onClose={() => setAckOpen(false)} onDone={() => { loadAcks(); onChanged(); }} />
    </Card>
  );
}
