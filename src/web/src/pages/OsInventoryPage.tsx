import { useCallback, useEffect, useState, type ReactNode } from "react";
import { Link } from "react-router";
import { ActionIcon, Alert, Anchor, Badge, Button, Card, Group, Loader, SimpleGrid, Stack, Table, Text, Tooltip } from "@mantine/core";
import { IconAlertTriangle, IconArrowBackUp, IconArrowUpCircle, IconCamera, IconDatabase, IconDeviceDesktop, IconRefresh, IconServer, IconVersions } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type OsInventory, type OsInventoryRow, type QuickAction, type ReadinessSeverity } from "../api";
import { useCan } from "../App";
import { useSiteScope } from "../siteScope";
import { FeatureOffHint, useFeatures } from "../features";
import { EmptyState, errorText, notifyError, notifySuccess, PageHeader, StatCard } from "../components/ui";
import { PrereleaseBadge } from "../components/ReleaseReadinessCard";
import { SupportAlert, SupportBadge } from "../components/SupportBadge";
import { PreviewCell } from "../components/ReleasePreviewCell";
import { ReleaseUpgradeModal } from "../components/ReleaseUpgradeModal";
import { SnapshotsModal } from "../components/SnapshotsModal";
import { UpgradeQueueCard } from "../components/UpgradeQueueCard";

const tabular = { fontVariantNumeric: "tabular-nums" } as const;

const severityColor: Record<ReadinessSeverity, string> = {
  Blocker: "red",
  Warning: "orange",
  Info: "gray",
};

const resultColor = { Ok: "teal", Warning: "yellow", Failed: "red" } as const;

/**
 * Hosts, bei denen nur noch der Schalter „Release-Upgrade ausführen" fehlt: Ein Release steht an, nichts blockiert,
 * und diesen Weg führt AIOPatcher selbst aus – dieselbe Bedingung wie UpgradeAction auf dem Server.
 */
const waitsForTheSwitch = (r: OsInventoryRow) =>
  r.upgradeAvailable && r.blockers === 0 && (r.method === "apt" || r.method === "do-release-upgrade");

interface QuickResult {
  status: "Ok" | "Warning" | "Failed";
  message: string;
}

interface BulkCheck {
  queued: number;
  skipped: number;
  offline: number;
}

/**
 * Inventar → OS-Inventar: für jeden Host das Betriebssystem, der laufende Kernel, wie lange das Release noch
 * Sicherheitsupdates bekommt und der letzte Stand der Release-Prüfung. Je Zeile Snapshot, Backup-Prüfung, Probelauf
 * und – nur mit Schalter, Freigabe und Snapshot – das Release-Upgrade selbst.
 */
export function OsInventoryPage() {
  const { t } = useTranslation();
  const can = useCan();
  const { isOn } = useFeatures();
  const { siteId } = useSiteScope();
  const [data, setData] = useState<OsInventory | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [results, setResults] = useState<Record<string, QuickResult>>({});
  const [upgrading, setUpgrading] = useState<string[] | null>(null);
  const [snapshotsOf, setSnapshotsOf] = useState<OsInventoryRow | null>(null);
  // Angeforderte Probeläufe: Host → Stand des letzten Ergebnisses beim Anfordern. Kommt ein neuerer, ist er fertig.
  const [previewWaiting, setPreviewWaiting] = useState<Record<string, string>>({});

  const query = siteId ? `?siteId=${encodeURIComponent(siteId)}` : "";

  const load = useCallback(() => {
    api.get<OsInventory>(`/api/os-inventory${query}`).then((r) => {
      setData(r);
      setError(null);
    }).catch((e) => setError(errorText(e)));
  }, [query]);

  // Die Antworten der Agents treffen nach und nach ein (Abrufintervall), deshalb nachladen.
  useEffect(() => {
    setData(null);
    load();
    const timer = setInterval(load, 15000);
    return () => clearInterval(timer);
  }, [load]);

  const checkAll = async () => {
    try {
      const r = await api.post<BulkCheck>(`/api/hosts/release-check${query}`);
      notifySuccess([
        t("releaseReport.queued", { count: r.queued }),
        r.offline > 0 ? t("releaseReport.queuedOffline", { count: r.offline }) : null,
        r.skipped > 0 ? t("releaseReport.queuedSkipped", { count: r.skipped }) : null,
      ].filter(Boolean).join(" · "));
      load();
    } catch (e) {
      notifyError(e);
    }
  };

  const snapshot = async (row: OsInventoryRow) => {
    setBusy(`${row.hostId}:snapshot`);
    try {
      const r = await api.post<{ name: string; host: string }>(`/api/hosts/${row.hostId}/snapshot`);
      const message = t("osInventory.snapshotStarted", { name: r.name });
      setResults((s) => ({ ...s, [row.hostId]: { status: "Ok", message } }));
      notifySuccess(row.host, message);
    } catch (e) {
      setResults((s) => ({ ...s, [row.hostId]: { status: "Failed", message: errorText(e) } }));
      notifyError(e, row.host);
    } finally {
      setBusy(null);
    }
  };

  const backup = async (row: OsInventoryRow) => {
    setBusy(`${row.hostId}:backup`);
    try {
      const r = await api.post<QuickResult>(`/api/checks/hosts/${row.hostId}/backup`);
      setResults((s) => ({ ...s, [row.hostId]: { status: r.status, message: r.message } }));
    } catch (e) {
      setResults((s) => ({ ...s, [row.hostId]: { status: "Failed", message: errorText(e) } }));
    } finally {
      setBusy(null);
    }
  };

  // Der Probelauf ändert nichts: Er fordert nur an, der Agent rechnet beim nächsten Abruf und das Ergebnis kommt hierher.
  const preview = async (row: OsInventoryRow) => {
    setBusy(`${row.hostId}:preview`);
    try {
      await api.post(`/api/hosts/${row.hostId}/release-preview`);
      setPreviewWaiting((w) => ({ ...w, [row.hostId]: row.preview?.checkedAt ?? "" }));
      notifySuccess(row.host, t("osInventory.previewQueued"));
      load();
    } catch (e) {
      notifyError(e, row.host);
    } finally {
      setBusy(null);
    }
  };

  const isWaiting = (row: OsInventoryRow) =>
    previewWaiting[row.hostId] !== undefined && (row.preview?.checkedAt ?? "") === previewWaiting[row.hostId];

  const s = data?.summary;
  const upgradable = (data?.hosts ?? []).filter((r) => r.upgrade.available);
  // Aus den laufenden Daten, nicht aus einer Kopie: so sieht der Dialog einen Probelauf, der während seiner Anzeige fertig wird.
  const upgradeRows = upgrading === null ? null : (data?.hosts ?? []).filter((r) => upgrading.includes(r.hostId));

  return (
    <>
      <PageHeader
        title={t("osInventory.title")}
        description={data
          ? `${t("releaseReport.generated", { date: formatDateTime(data.generatedAt) })} · ${t(`releaseReport.channel_${data.channel}`)}`
          : t("osInventory.description")}
        actions={data && (
          <Group gap="sm">
            {can.admin && isOn("ReleaseUpgrades") && (
              <Button color="red" leftSection={<IconArrowUpCircle size={16} />} disabled={upgradable.length === 0}
                onClick={() => setUpgrading(upgradable.map((r) => r.hostId))}>
                {t("osInventory.upgradeAll", { count: upgradable.length })}
              </Button>
            )}
            {can.operate && data.releaseChecks && (
              <Button variant="gradient" className="gradient-button" leftSection={<IconRefresh size={16} />} onClick={() => void checkAll()}>
                {t("releaseReport.checkAll")}
              </Button>
            )}
          </Group>
        )}
      />

      {error ? (
        <Alert color="red" icon={<IconAlertTriangle size={18} />}>{error}</Alert>
      ) : !data ? (
        <Loader />
      ) : (
        <Stack gap="md">
          {!data.releaseChecks && <FeatureOffHint feature="ReleaseReadiness" />}

          {/* Ist der Upgrade-Schalter aus, verschwindet der Knopf ersatzlos – an der Zeile steht dann „Bereit" und
              sonst nichts. Also sagt die Seite, woran es liegt, aber nur wenn wirklich ein Host darauf wartet. */}
          {can.admin && !isOn("ReleaseUpgrades") && data.hosts.some(waitsForTheSwitch)
            && <FeatureOffHint feature="ReleaseUpgrades" />}

          {/* Support-Ende hängt nicht an der Release-Prüfung: Die Daten stehen auch ohne Schalter und ohne Agent da. */}
          <SupportAlert unsupported={s!.unsupported} ending={s!.supportEnding} />

          {/* Die Schlange steht über der Liste: Was gerade läuft, ist das Wichtigste auf dieser Seite. */}
          <UpgradeQueueCard queue={data.queue} canAdmin={can.admin} onChanged={load} />

          <SimpleGrid cols={{ base: 2, md: 4 }} spacing="md">
            <StatCard label={t("osInventory.statHosts")} value={s!.hosts} icon={<IconDeviceDesktop size={20} />} color="violet"
              hint={t("osInventory.statHostsHint", { linux: s!.linux, windows: s!.hosts - s!.linux })} />
            <StatCard label={t("releaseReport.statUpgrade")} value={s!.upgradeAvailable} icon={<IconVersions size={20} />} color="blue"
              hint={t("releaseReport.statUpgradeHint", { count: s!.checkable })} />
            <StatCard label={t("releaseReport.statReady")} value={s!.ready} icon={<IconArrowUpCircle size={20} />} color="teal"
              hint={t("releaseReport.statReadyHint")} />
            <StatCard label={t("releaseReport.statBlocked")} value={s!.blocked} icon={<IconAlertTriangle size={20} />} color="red"
              hint={t("releaseReport.statBlockedHint")} />
          </SimpleGrid>

          {data.hosts.length === 0 ? (
            <Card>
              <EmptyState icon={<IconServer size={28} />} title={t("osInventory.emptyTitle")} text={t("osInventory.emptyText")} />
            </Card>
          ) : (
            <Card p={0}>
              <Table.ScrollContainer minWidth={1400}>
                <Table>
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t("jobs.colHost")}</Table.Th>
                      <Table.Th>{t("osInventory.colOs")}</Table.Th>
                      <Table.Th>{t("osInventory.colKernel")}</Table.Th>
                      <Table.Th>{t("osInventory.colRelease")}</Table.Th>
                      <Table.Th>{t("releaseReport.colNext")}</Table.Th>
                      <Table.Th>{t("osInventory.colPreview")}</Table.Th>
                      <Table.Th>{t("releaseReport.colChecked")}</Table.Th>
                      <Table.Th>{t("osInventory.colActions")}</Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {data.hosts.map((r) => (
                      <Table.Tr key={r.hostId}>
                        <Table.Td>
                          <Anchor component={Link} to={`/hosts/${r.hostId}`} size="sm" fw={600}>{r.host}</Anchor>
                          <Text size="xs" c="dimmed">{r.site}</Text>
                        </Table.Td>
                        <Table.Td>
                          <Stack gap={2} align="flex-start">
                            <Text size="sm">{r.os}</Text>
                            <Text size="xs" c="dimmed">{[r.codename, r.versionId ?? r.osVersion].filter(Boolean).join(" · ") || "–"}</Text>
                            <SupportBadge support={r.support} />
                          </Stack>
                        </Table.Td>
                        <Table.Td>
                          <Text size="xs" ff="monospace">{r.kernel ?? "–"}</Text>
                        </Table.Td>
                        <Table.Td>
                          <Group gap="xs" wrap="nowrap">
                            <ReleaseStatus row={r} enabled={data.releaseChecks} />
                            {r.warnings > 0 && <Badge size="sm" color="orange">{t("releaseReport.warnings", { count: r.warnings })}</Badge>}
                          </Group>
                          {r.findings.length > 0 && (
                            <Group gap={4} wrap="wrap" mt={4}>
                              {r.findings.map((f, index) => (
                                <Tooltip key={`${f.code}-${index}`} label={f.detail ?? t(`release.severity_${f.severity}`)} multiline maw={360} openDelay={300}>
                                  <Badge size="sm" color={severityColor[f.severity]}>
                                    {t(`release.finding_${f.code}`, { defaultValue: f.code })}
                                  </Badge>
                                </Tooltip>
                              ))}
                            </Group>
                          )}
                        </Table.Td>
                        <Table.Td>
                          <Group gap="xs" wrap="nowrap">
                            <Text size="sm">{r.targetName ?? "–"}</Text>
                            {r.targetIsPrerelease && <PrereleaseBadge />}
                          </Group>
                          {r.upgradeAvailable && r.method !== "none" && <Text size="xs" c="dimmed">{t(`release.method_${r.method}`)}</Text>}
                        </Table.Td>
                        <Table.Td>
                          {can.operate
                            ? <PreviewCell row={r} waiting={isWaiting(r)} disabled={busy !== null} onStart={() => void preview(r)} />
                            : <Text size="xs" c="dimmed">–</Text>}
                        </Table.Td>
                        <Table.Td>
                          <Text size="sm" style={tabular}>{r.checkedAt ? formatRelative(r.checkedAt) : r.canCheck ? t("common.never") : "–"}</Text>
                        </Table.Td>
                        <Table.Td>
                          {can.operate ? (
                            <Stack gap={4}>
                              <Group gap="xs" wrap="nowrap">
                                <QuickButton action={r.snapshot} label={t("osInventory.snapshot")} icon={<IconCamera size={12} />}
                                  hint={t("osInventory.snapshotHint", { integration: r.snapshot.integration, machine: r.snapshot.machine })}
                                  loading={busy === `${r.hostId}:snapshot`} disabled={busy !== null} onClick={() => void snapshot(r)} />
                                <QuickButton action={r.backup} label={t("osInventory.backup")} icon={<IconDatabase size={12} />}
                                  hint={t("osInventory.backupHint", { integration: r.backup.integration, machine: r.backup.machine })}
                                  loading={busy === `${r.hostId}:backup`} disabled={busy !== null} onClick={() => void backup(r)} />
                                {r.backup.available && (
                                  <Tooltip label={t("osInventory.snapshotsHint")} multiline w={300}>
                                    <ActionIcon variant="light" size="sm" aria-label={t("snapshots.title", { host: r.host })}
                                      onClick={() => setSnapshotsOf(r)}>
                                      <IconArrowBackUp size={14} />
                                    </ActionIcon>
                                  </Tooltip>
                                )}
                                {can.admin && r.upgrade.available && (
                                  <Tooltip label={t("osInventory.upgradeHint", { target: r.targetName })} multiline w={300}>
                                    <Button size="compact-xs" variant="light" color="red" leftSection={<IconArrowUpCircle size={12} />}
                                      onClick={() => setUpgrading([r.hostId])}>
                                      {t("osInventory.upgrade")}
                                    </Button>
                                  </Tooltip>
                                )}
                              </Group>
                              {results[r.hostId] && (
                                <Group gap={6} wrap="nowrap" align="flex-start">
                                  <Badge size="sm" color={resultColor[results[r.hostId].status]} style={{ flexShrink: 0 }}>
                                    {t(`checks.status${results[r.hostId].status}`)}
                                  </Badge>
                                  <Text size="xs" c="dimmed" maw={260} lineClamp={3}>{results[r.hostId].message}</Text>
                                </Group>
                              )}
                            </Stack>
                          ) : (
                            <Text size="xs" c="dimmed">–</Text>
                          )}
                        </Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            </Card>
          )}

          <Text size="xs" c="dimmed">{t("osInventory.explain")}</Text>
        </Stack>
      )}

      <ReleaseUpgradeModal rows={upgradeRows} openKey={upgrading?.join(",") ?? null} onClose={() => setUpgrading(null)} onDone={load}
        previewWaiting={isWaiting} onPreview={(row) => void preview(row)} />

      <SnapshotsModal hostId={snapshotsOf?.hostId ?? null} host={snapshotsOf?.host ?? ""}
        onClose={() => setSnapshotsOf(null)} onDone={load} />
    </>
  );
}

/** Ergebnis der letzten Release-Prüfung: ohne Prüfung, nie geprüft, Blocker, bereit oder schon neuestes Release. */
function ReleaseStatus({ row, enabled }: { row: OsInventoryRow; enabled: boolean }) {
  const { t } = useTranslation();
  // Ohne Ergebnis und ohne Aussicht auf eines (Windows, Agent ohne das Modul, Schalter aus): gar keine Prüfung.
  if (!row.checkedAt && (!enabled || !row.canCheck)) {
    return (
      <Tooltip label={enabled ? t("osInventory.noCheckHint") : t("osInventory.featureOffHint")} multiline w={320}>
        <Badge size="sm" variant="outline" color="gray">{t("osInventory.noCheck")}</Badge>
      </Tooltip>
    );
  }

  if (!row.checkedAt) return <Badge size="sm" variant="outline" color="gray">{t("releaseReport.statusUnchecked")}</Badge>;
  if (!row.upgradeAvailable) return <Badge size="sm" color="gray">{t("release.newest")}</Badge>;
  if (row.blockers > 0) return <Badge size="sm" color="red">{t("releaseReport.statusBlocked", { count: row.blockers })}</Badge>;
  // „Bereit" heißt: AIOPatcher kann es starten. Bei Windows und Proxmox nicht – da steht nur, dass es ansteht.
  if (row.method === "windows" || row.method === "proxmox") return <Badge size="sm" color="blue">{t("releaseReport.statusOffered")}</Badge>;
  return <Badge size="sm" color="teal">{t("releaseReport.statusReady")}</Badge>;
}

/**
 * Schnellknopf je Zeile: aktiv nur, wenn der Host einer Proxmox-/Hetzner-Verbindung zugeordnet ist und der Schalter
 * an ist. Sonst ausgegraut, und der Tooltip sagt warum.
 */
function QuickButton({ action, label, icon, hint, loading, disabled, onClick }: {
  action: QuickAction; label: string; icon: ReactNode; hint: string; loading: boolean; disabled: boolean; onClick: () => void;
}) {
  const { t } = useTranslation();
  const reason = action.reason ? t(`osInventory.reason_${action.reason}`, { integration: action.integration ?? "?" }) : null;
  return (
    <Tooltip label={reason ?? hint} multiline w={300}>
      <span>
        <Button size="compact-xs" variant="light" leftSection={icon} loading={loading}
          disabled={!action.available || (disabled && !loading)} onClick={onClick}>
          {label}
        </Button>
      </span>
    </Tooltip>
  );
}
