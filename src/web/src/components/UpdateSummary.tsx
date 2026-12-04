import { useCallback, useEffect, useState } from "react";
import { ActionIcon, Alert, Badge, Button, Card, Group, Loader, Stack, Table, Text, Tooltip } from "@mantine/core";
import { IconAlertTriangle, IconExternalLink, IconInfoCircle, IconPackageImport, IconPackageOff, IconRefresh, IconSparkles } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatRelative, kbArticleUrl, kbOf, updateCatalogUrl, type HostSummary, type HostUpdateSummary, type JobUpdate } from "../api";
import { useCan } from "../App";
import { useFeatures } from "../features";
import { HoldModal } from "../pages/RulesPage";
import { explainUpdateError } from "../updateErrors";
import { ChangelogModal } from "./ChangelogModal";
import { GuidePanel } from "./GuidePanel";
import { UpdatePackageModal } from "./UpdateFixes";
import { CardTitle, notifyError } from "./ui";

/** "Was bringen diese Updates?": KI-Zusammenfassung aller anstehenden Updates eines Hosts (nur wenn KI eingerichtet). */
export function HostUpdateSummaryCard({ hostId, updateCount }: { hostId: string; updateCount: number }) {
  const { t } = useTranslation();
  const can = useCan();
  const [data, setData] = useState<HostUpdateSummary | null>(null);

  const load = useCallback(async () => {
    try {
      setData(await api.get<HostUpdateSummary>(`/api/hosts/${hostId}/updates/summary`));
    } catch {
      setData(null);
    }
  }, [hostId]);

  useEffect(() => {
    void load();
  }, [load, updateCount]);

  // Solange die KI arbeitet, alle 5 Sekunden nachsehen
  useEffect(() => {
    if (data?.state !== "pending") return;
    const timer = setTimeout(() => void load(), 5000);
    return () => clearTimeout(timer);
  }, [data, load]);

  if (!data || data.state === "off" || data.state === "none") return null;

  const refresh = async () => {
    try {
      await api.post(`/api/hosts/${hostId}/updates/summary`);
      setData({ ...data, state: "pending", text: null });
    } catch (e) {
      notifyError(e);
    }
  };

  return (
    <Card>
      <CardTitle icon={<IconSparkles size={18} />}
        badge={data.model ? <Badge size="sm" variant="light" color="grape" tt="none">{data.model}</Badge> : undefined}
        actions={can.operate && (
          <Tooltip label={t("summary.refresh")}>
            <ActionIcon size="sm" variant="subtle" color="gray" onClick={() => void refresh()} aria-label={t("summary.refresh")}><IconRefresh size={14} /></ActionIcon>
          </Tooltip>
        )}>
        {t("summary.hostTitle")}
      </CardTitle>
      {data.state === "error" && <Alert color="red" icon={<IconAlertTriangle size={18} />}>{data.error}</Alert>}
      {data.text && <Text size="sm" style={{ whiteSpace: "pre-wrap" }}>{data.text}</Text>}
      {data.state === "pending" && (
        <Group gap="xs" mt={data.text ? "xs" : 0}>
          <Loader size="xs" />
          <Text size="xs" c="dimmed">{data.text ? t("summary.updating") : t("summary.pending")}</Text>
        </Group>
      )}
      {data.createdAt && data.state === "ready" && <Text size="xs" c="dimmed" mt="xs">{t("summary.created", { when: formatRelative(data.createdAt), count: data.updateCount })}</Text>}
    </Card>
  );
}

/**
 * Patch-Job: welche Updates beim Start anstanden, ob sie installiert wurden, mit Zusammenfassung und Patchnotes.
 * Gescheiterte Updates stehen oben mit Fehlercode in Klartext und den nächsten Schritten (Katalog, KB-Artikel,
 * zurückhalten); der Host wird für „Zurückhalten“ gebraucht.
 */
export function JobUpdatesCard({ jobId, finished, host }: { jobId: string; finished: boolean; host?: JobHost }) {
  const { t } = useTranslation();
  const can = useCan();
  const { isOn } = useFeatures();
  const [items, setItems] = useState<JobUpdate[] | null>(null);
  const [open, setOpen] = useState<JobUpdate | null>(null);
  const [holdFor, setHoldFor] = useState<{ pattern: string; hostId: string } | undefined>(undefined);
  const [packageKb, setPackageKb] = useState<string | null>(null);

  useEffect(() => {
    api.get<JobUpdate[]>(`/api/jobs/${jobId}/updates`).then(setItems).catch(() => setItems([]));
  }, [jobId, finished]);

  if (!items || items.length === 0) return null;

  const color = { installed: "teal", notInstalled: "orange", planned: "gray", failed: "red", unknown: "gray" } as const;
  const failed = items.filter((u) => u.state === "failed");
  const windows = failed.some((u) => kbOfFailure(u) !== null);

  return (
    <Card p={0}>
      <CardTitle inset>{t("summary.jobTitle", { count: items.length })}</CardTitle>
      {failed.length > 0 && (
        <Stack gap="sm" px="md" pb="md">
          <Alert color="red" icon={<IconAlertTriangle size={18} />} title={t("summary.failedTitle", { count: failed.length })}>
            <Stack gap="md">
              {failed.slice(0, 3).map((u) => (
                <FailedUpdate key={u.name} update={u} host={host} canOperate={can.operate}
                  canFix={can.admin && isOn("UpdateFixes")} onHold={setHoldFor} onPackage={setPackageKb} />
              ))}
              {failed.length > 3 && <Text size="xs">{t("summary.failedMore", { count: failed.length - 3 })}</Text>}
            </Stack>
          </Alert>
          {windows && <GuidePanel topic="WindowsUpdateFailed" />}
        </Stack>
      )}
      <Table.ScrollContainer minWidth={700}>
        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t("hostDetail.package")}</Table.Th>
              <Table.Th>{t("summary.versions")}</Table.Th>
              <Table.Th>{t("summary.state")}</Table.Th>
              <Table.Th>{t("summary.what")}</Table.Th>
              <Table.Th w={40} />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {items.map((u) => (
              <Table.Tr key={`${u.name}-${u.to}`}>
                <Table.Td>
                  <Group gap={6} wrap="nowrap">
                    {u.security && <Badge color="pink" size="sm">Security</Badge>}
                    <Text size="sm" fw={500}>{u.name}</Text>
                  </Group>
                </Table.Td>
                <Table.Td><Text size="xs" ff="monospace" c="dimmed" style={{ whiteSpace: "nowrap" }}>{u.from ?? t("hostDetail.new")} → {u.to}</Text></Table.Td>
                <Table.Td>
                  <Badge size="sm" variant="light" color={color[u.state]}>{t(`summary.state_${u.state}`)}</Badge>
                  {u.state === "failed" && u.code && <Text size="xs" c="red" ff="monospace" mt={2}>{u.code}</Text>}
                </Table.Td>
                <Table.Td>
                  {u.state === "failed"
                    ? <Text size="xs" c="red" lineClamp={3}>{explainUpdateError(t, u.code) ?? u.reason ?? t("summary.failedNoCode")}</Text>
                    : <Text size="xs" c={u.summary ? undefined : "dimmed"} lineClamp={3}>{u.summary ?? (u.hasChangelog ? t("summary.noSummary") : "–")}</Text>}
                </Table.Td>
                <Table.Td>
                  {u.hasChangelog && (
                    <Tooltip label={t("changelog.show")}>
                      <ActionIcon size="sm" variant="subtle" color="gray" onClick={() => setOpen(u)} aria-label={t("changelog.show")}><IconInfoCircle size={14} /></ActionIcon>
                    </Tooltip>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      <ChangelogModal name={open?.name ?? null} version={open?.to ?? undefined} from={open?.from ?? undefined} onClose={() => setOpen(null)} />
      {host && (
        <UpdatePackageModal hostId={host.id} kb={packageKb} opened={packageKb !== null} onClose={() => setPackageKb(null)} />
      )}
      {host && (
        <HoldModal
          opened={holdFor !== undefined}
          sites={[]}
          hosts={[host]}
          initial={holdFor}
          onClose={() => setHoldFor(undefined)}
          onSaved={() => setHoldFor(undefined)}
        />
      )}
    </Card>
  );
}

/** Host eines Jobs, soweit die Karte ihn braucht (Vorbelegung der Rückhalte-Regel). */
export type JobHost = Pick<HostSummary, "id" | "name" | "siteName">;

/** KB-Nummer eines Fehlschlags: erst was der Host gemeldet hat, sonst aus dem Titel. */
function kbOfFailure(update: JobUpdate): string | null {
  return update.package && /^KB\d{6,8}$/i.test(update.package) ? update.package.toUpperCase() : kbOf(update.name);
}

/** Ein gescheitertes Update: Code in Klartext und die drei nächsten Schritte. */
function FailedUpdate({
  update,
  host,
  canOperate,
  canFix,
  onHold,
  onPackage,
}: {
  update: JobUpdate;
  host?: JobHost;
  canOperate: boolean;
  /** Admin und Schalter „Update-Pakete von Hand“ an: Paket aus dem Katalog installieren */
  canFix: boolean;
  onHold: (hold: { pattern: string; hostId: string }) => void;
  onPackage: (kb: string) => void;
}) {
  const { t } = useTranslation();
  const kb = kbOfFailure(update);
  const text = explainUpdateError(t, update.code) ?? update.reason ?? t("summary.failedNoCode");
  return (
    <div>
      <Text size="sm" fw={600}>{update.name}</Text>
      {update.code && <Text size="xs" ff="monospace" mt={2}>{t("summary.failedCode", { code: update.code })}</Text>}
      <Text size="sm" mt={4}>{text}</Text>
      <Group gap="xs" mt="xs">
        <Button
          size="compact-xs"
          variant="light"
          color="red"
          component="a"
          href={updateCatalogUrl(kb ?? update.name)}
          target="_blank"
          rel="noreferrer"
          leftSection={<IconExternalLink size={12} />}
        >
          {t("summary.failedCatalog")}
        </Button>
        {kb && (
          <Button size="compact-xs" variant="subtle" color="red" component="a" href={kbArticleUrl(kb)} target="_blank" rel="noreferrer"
            leftSection={<IconInfoCircle size={12} />}>
            {t("summary.failedArticle")}
          </Button>
        )}
        {canFix && host && (
          <Button size="compact-xs" variant="subtle" color="red" leftSection={<IconPackageImport size={12} />} onClick={() => onPackage(kb ?? "")}>
            {t("summary.failedPackage")}
          </Button>
        )}
        {canOperate && host && (
          <Button size="compact-xs" variant="subtle" color="red" leftSection={<IconPackageOff size={12} />}
            onClick={() => onHold({ pattern: kb ?? update.name, hostId: host.id })}>
            {t("summary.failedHold")}
          </Button>
        )}
      </Group>
    </div>
  );
}
