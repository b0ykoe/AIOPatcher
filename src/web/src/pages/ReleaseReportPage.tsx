import { useCallback, useEffect, useState } from "react";
import { Link } from "react-router";
import { Alert, Anchor, Badge, Button, Card, Group, Loader, SimpleGrid, Stack, Table, Text, Tooltip } from "@mantine/core";
import { IconAlertTriangle, IconArrowUpCircle, IconDownload, IconPrinter, IconRefresh, IconServer, IconVersions } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type ReadinessSeverity, type ReleaseChannel, type ReleaseMethod, type Support } from "../api";
import { useCan } from "../App";
import { useSiteScope } from "../siteScope";
import { FeatureOffHint } from "../features";
import { EmptyState, errorText, notifyError, notifySuccess, PageHeader, StatCard } from "../components/ui";
import { PrereleaseBadge } from "../components/ReleaseReadinessCard";
import { SupportAlert, SupportBadge } from "../components/SupportBadge";

const tabular = { fontVariantNumeric: "tabular-nums" } as const;

const severityColor: Record<ReadinessSeverity, string> = {
  Blocker: "red",
  Warning: "orange",
  Info: "gray",
};

interface Finding {
  code: string;
  severity: ReadinessSeverity;
  detail: string | null;
}

interface ReleaseRow {
  hostId: string;
  host: string;
  site: string;
  os: string;
  status: string;
  codename: string | null;
  versionId: string | null;
  targetName: string | null;
  method: ReleaseMethod;
  upgradeAvailable: boolean;
  blockers: number;
  warnings: number;
  checkedAt: string | null;
  findings: Finding[];
  /** Ziel ist eine Vorabversion (nur im Kanal "prerelease") */
  targetIsPrerelease?: boolean;
  /** Sicherheitsunterstützung des laufenden Releases; null = kein Datum bekannt */
  support?: Support | null;
}

interface ReleaseReport {
  generatedAt: string;
  siteName: string | null;
  /** Schalter „Upgrade-Bereitschaft“ an; sonst bleibt der Bericht leer. */
  enabled: boolean;
  summary: {
    hosts: number; checked: number; unchecked: number; upgradeAvailable: number; ready: number; blocked: number; newest: number;
    /** Hosts auf einem Release ohne Sicherheitsunterstützung */
    unsupported: number;
    /** Hosts, deren Unterstützung in weniger als einem halben Jahr endet */
    supportEnding: number;
  };
  hosts: ReleaseRow[];
  /** Release-Kanal (Einstellungen → Allgemein) */
  channel?: ReleaseChannel;
}

interface BulkCheck {
  queued: number;
  skipped: number;
  offline: number;
}

/**
 * Bericht „Distro-Upgrade“: für jeden Linux-Host, wie lange sein Release noch Sicherheitsupdates bekommt, welches
 * Release als nächstes käme und was ihm im Weg steht, dazu ein Knopf, der alle Hosts auf einmal prüfen lässt. Der
 * Bericht selbst ist nur lesend; gestartet wird ein Upgrade im OS-Inventar.
 */
export function ReleaseReportPage() {
  const { t } = useTranslation();
  const can = useCan();
  const { siteId, mirror } = useSiteScope();
  const [report, setReport] = useState<ReleaseReport | null>(null);
  const [error, setError] = useState<string | null>(null);

  const query = siteId ? `?siteId=${encodeURIComponent(siteId)}` : "";

  const load = useCallback(() => {
    api.get<ReleaseReport>(`/api/reports/release${query}`).then((r) => {
      setReport(r);
      setError(null);
    }).catch((e) => setError(errorText(e)));
  }, [query]);

  // Die Antworten der Agents treffen nach und nach ein (Abrufintervall), deshalb nachladen.
  useEffect(() => {
    setReport(null);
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

  const s = report?.summary;

  return (
    <>
      <PageHeader
        title={t("release.title")}
        description={report
          ? `${t("releaseReport.generated", { date: formatDateTime(report.generatedAt) })} · ${t(`releaseReport.channel_${report.channel ?? "stable"}`)}`
          : undefined}
        actions={
          <Group gap="sm" className="no-print">
            {can.operate && !mirror && report?.enabled && (
              <Button variant="gradient" className="gradient-button" leftSection={<IconRefresh size={16} />} onClick={() => void checkAll()}>
                {t("releaseReport.checkAll")}
              </Button>
            )}
            {!mirror && (
              <Button component="a" href={`/api/reports/release.csv${query}`} variant="light" leftSection={<IconDownload size={16} />}>
                CSV
              </Button>
            )}
            <Button variant="light" leftSection={<IconPrinter size={16} />} onClick={() => window.print()}>
              {t("reports.print")}
            </Button>
          </Group>
        }
      />

      {error ? (
        <Alert color="red" icon={<IconAlertTriangle size={18} />}>{error}</Alert>
      ) : !report ? (
        <Loader />
      ) : !report.enabled ? (
        <Card><EmptyState icon={<IconVersions size={28} />} title={t("release.title")} text={t("releaseReport.featureOff")} action={<FeatureOffHint feature="ReleaseReadiness" />} /></Card>
      ) : (
        <Stack gap="md">
          <Text className="print-only" fw={700}>
            AIOPatcher · {t("release.title")} · {report.siteName ?? t("hostsPage.allSites")} · {formatDateTime(report.generatedAt)}
          </Text>

          {/* Steht bewusst über den Kennzahlen und wird mitgedruckt: Das ist der Grund, überhaupt zu upgraden. */}
          <SupportAlert unsupported={s!.unsupported} ending={s!.supportEnding} />

          <SimpleGrid cols={{ base: 2, md: 4 }} spacing="md">
            <StatCard label={t("releaseReport.statUpgrade")} value={s!.upgradeAvailable} icon={<IconVersions size={20} />} color="blue"
              hint={t("releaseReport.statUpgradeHint", { count: s!.hosts })} />
            <StatCard label={t("releaseReport.statReady")} value={s!.ready} icon={<IconArrowUpCircle size={20} />} color="teal"
              hint={t("releaseReport.statReadyHint")} />
            <StatCard label={t("releaseReport.statBlocked")} value={s!.blocked} icon={<IconAlertTriangle size={20} />} color="red"
              hint={t("releaseReport.statBlockedHint")} />
            <StatCard label={t("releaseReport.statChecked")} value={`${s!.checked} / ${s!.hosts}`} icon={<IconRefresh size={20} />} color="violet"
              hint={s!.unchecked > 0 ? t("releaseReport.statCheckedHint", { count: s!.unchecked }) : t("releaseReport.statCheckedAll")} />
          </SimpleGrid>

          {report.hosts.length === 0 ? (
            <Card>
              <EmptyState icon={<IconServer size={28} />} title={t("releaseReport.noneTitle")} text={t("releaseReport.noneText")} />
            </Card>
          ) : (
            <Card p={0}>
              <Table.ScrollContainer minWidth={960}>
                <Table>
                  <Table.Thead>
                    <Table.Tr>
                      <Table.Th>{t("jobs.colHost")}</Table.Th>
                      <Table.Th>{t("releaseReport.colCurrent")}</Table.Th>
                      <Table.Th>{t("releaseReport.colNext")}</Table.Th>
                      <Table.Th>{t("jobs.colStatus")}</Table.Th>
                      <Table.Th>{t("releaseReport.colFindings")}</Table.Th>
                      <Table.Th>{t("releaseReport.colChecked")}</Table.Th>
                    </Table.Tr>
                  </Table.Thead>
                  <Table.Tbody>
                    {report.hosts.map((r) => (
                      <Table.Tr key={r.hostId}>
                        <Table.Td>
                          <Anchor component={Link} to={`/hosts/${r.hostId}`} size="sm" fw={600}>{r.host}</Anchor>
                          <Text size="xs" c="dimmed">{r.site}</Text>
                        </Table.Td>
                        <Table.Td>
                          <Stack gap={2} align="flex-start">
                            <Text size="sm">{r.codename ?? r.versionId ?? "–"}</Text>
                            <Text size="xs" c="dimmed">{r.os}</Text>
                            <SupportBadge support={r.support} />
                          </Stack>
                        </Table.Td>
                        <Table.Td>
                          <Group gap="xs" wrap="nowrap">
                            <Text size="sm">{r.targetName ?? "–"}</Text>
                            {r.targetIsPrerelease && <PrereleaseBadge />}
                          </Group>
                          {r.upgradeAvailable && r.method !== "none" && <Text size="xs" c="dimmed">{t(`release.method_${r.method}`)}</Text>}
                        </Table.Td>
                        <Table.Td>
                          <Group gap="xs" wrap="nowrap">
                            <StatusBadge row={r} />
                            {r.warnings > 0 && <Badge size="sm" color="orange">{t("releaseReport.warnings", { count: r.warnings })}</Badge>}
                          </Group>
                        </Table.Td>
                        <Table.Td>
                          {r.findings.length === 0 ? (
                            <Text size="xs" c="dimmed">{r.checkedAt ? t("releaseReport.noFindings") : "–"}</Text>
                          ) : (
                            <Group gap="xs" wrap="wrap">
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
                          <Text size="sm" style={tabular}>{r.checkedAt ? formatRelative(r.checkedAt) : t("common.never")}</Text>
                        </Table.Td>
                      </Table.Tr>
                    ))}
                  </Table.Tbody>
                </Table>
              </Table.ScrollContainer>
            </Card>
          )}

          <Text size="xs" c="dimmed">{t("releaseReport.explain")}</Text>
        </Stack>
      )}
    </>
  );
}

/** Ein Zustand je Host: nie geprüft, Blocker, bereit oder schon auf dem neuesten Release. */
function StatusBadge({ row }: { row: ReleaseRow }) {
  const { t } = useTranslation();
  if (!row.checkedAt) return <Badge size="sm" variant="outline" color="gray">{t("releaseReport.statusUnchecked")}</Badge>;
  if (!row.upgradeAvailable) return <Badge size="sm" color="gray">{t("release.newest")}</Badge>;
  if (row.blockers > 0) return <Badge size="sm" color="red">{t("releaseReport.statusBlocked", { count: row.blockers })}</Badge>;
  // „Bereit" heißt: AIOPatcher kann es starten. Bei Windows und Proxmox nicht – da steht nur, dass es ansteht.
  if (row.method === "windows" || row.method === "proxmox") return <Badge size="sm" color="blue">{t("releaseReport.statusOffered")}</Badge>;
  return <Badge size="sm" color="teal">{t("releaseReport.statusReady")}</Badge>;
}
