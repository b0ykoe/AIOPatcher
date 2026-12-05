import { useCallback, useEffect, useState } from "react";
import { Alert, Badge, Button, Group, Loader, Modal, Stack, Table, Text, Tooltip } from "@mantine/core";
import { IconAlertTriangle, IconArrowBackUp, IconTrash } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type SnapshotList, type RollbackStarted } from "../api";
import { useCan } from "../App";
import { confirmAction, EmptyState, errorText, notifyError, notifySuccess } from "./ui";
import { formatBytes } from "./ContainerManager";

/**
 * Snapshots einer Maschine: der Weg zurück und das Aufräumen. Beides gehört zusammen, weil beides dieselbe Liste
 * braucht – welcher Snapshot ist von wann, welcher ist von AIOPatcher, und welcher liegt nur noch herum.
 *
 * Zurückrollen ist die einzige Aktion im Werkzeug, die Daten vernichtet: Alles, was seit dem Snapshot passiert ist,
 * ist danach weg. Deshalb nur mit Schalter und Admin-Recht, und nur nach einer Bestätigung, die Host, Snapshot und
 * Zeitpunkt nennt.
 */
export function SnapshotsModal({ hostId, host, onClose, onDone }: {
  hostId: string | null;
  host: string;
  onClose: () => void;
  onDone: () => void;
}) {
  const { t } = useTranslation();
  const can = useCan();
  const [data, setData] = useState<SnapshotList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);

  const load = useCallback(() => {
    if (!hostId) return;
    setError(null);
    api.get<SnapshotList>(`/api/hosts/${hostId}/snapshots`)
      .then(setData)
      .catch((e) => setError(errorText(e)));
  }, [hostId]);

  useEffect(() => {
    setData(null);
    load();
  }, [load]);

  if (!hostId) return null;

  const remove = (name: string) => {
    confirmAction({
      title: t("snapshots.deleteTitle", { name }),
      message: t("snapshots.deleteText"),
      confirmLabel: t("snapshots.delete"),
      danger: true,
      onConfirm: async () => {
        setBusy(name);
        try {
          await api.delete(`/api/hosts/${hostId}/snapshots/${encodeURIComponent(name)}`);
          notifySuccess(host, t("snapshots.deleted", { name }));
          load();
        } catch (e) {
          notifyError(e, host);
        } finally {
          setBusy(null);
        }
      },
    });
  };

  const rollback = (name: string, createdAt: string | null) => {
    confirmAction({
      title: t("snapshots.rollbackTitle", { host }),
      message: t(data?.rebuild ? "snapshots.rollbackTextRebuild" : "snapshots.rollbackText", {
        name,
        date: createdAt ? formatDateTime(createdAt) : "?",
      }),
      confirmLabel: t("snapshots.rollback"),
      danger: true,
      onConfirm: async () => {
        setBusy(name);
        try {
          const result = await api.post<RollbackStarted>(`/api/hosts/${hostId}/snapshots/${encodeURIComponent(name)}/rollback`);
          notifySuccess(host, t(result.started ? "snapshots.rolledBack" : "snapshots.rolledBackStopped", { name }));
          onDone();
          load();
        } catch (e) {
          notifyError(e, host);
        } finally {
          setBusy(null);
        }
      },
    });
  };

  const own = (data?.snapshots ?? []).filter((s) => s.byAioPatcher);

  return (
    <Modal opened onClose={onClose} size="xl" title={<Text fw={800}>{t("snapshots.title", { host })}</Text>}>
      <Stack gap="md">
        {data && (
          <Text size="xs" c="dimmed">
            {[data.integration, data.machine].filter(Boolean).join(" · ")}
          </Text>
        )}

        {own.length > 1 && (
          <Alert color="blue" icon={<IconAlertTriangle size={18} />}>
            {t("snapshots.cleanupHint", { count: own.length })}
          </Alert>
        )}

        {error ? (
          <Alert color="red" icon={<IconAlertTriangle size={18} />}>{error}</Alert>
        ) : !data ? (
          <Loader />
        ) : data.snapshots.length === 0 ? (
          <EmptyState icon={<IconArrowBackUp size={28} />} title={t("snapshots.emptyTitle")} text={t("snapshots.emptyText")} />
        ) : (
          <Table>
            <Table.Thead>
              <Table.Tr>
                <Table.Th>{t("snapshots.colName")}</Table.Th>
                <Table.Th>{t("snapshots.colCreated")}</Table.Th>
                <Table.Th ta="right">{t("snapshots.colSize")}</Table.Th>
                <Table.Th>{t("snapshots.colActions")}</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {data.snapshots.map((s) => (
                <Table.Tr key={s.name}>
                  <Table.Td>
                    <Group gap={6} wrap="nowrap">
                      <Text size="sm" fw={600} ff="monospace">{s.name}</Text>
                      {s.byAioPatcher && <Badge size="sm" variant="light">{t("snapshots.byAioPatcher")}</Badge>}
                    </Group>
                    {s.description && <Text size="xs" c="dimmed" maw={420} lineClamp={2}>{s.description}</Text>}
                  </Table.Td>
                  <Table.Td>
                    {s.createdAt ? (
                      <Tooltip label={formatDateTime(s.createdAt)}>
                        <Text size="sm" style={{ fontVariantNumeric: "tabular-nums" }}>{formatRelative(s.createdAt)}</Text>
                      </Tooltip>
                    ) : (
                      <Text size="sm" c="dimmed">–</Text>
                    )}
                  </Table.Td>
                  <Table.Td ta="right">
                    <Text size="sm" style={{ fontVariantNumeric: "tabular-nums" }}>{s.sizeBytes ? formatBytes(s.sizeBytes) : "–"}</Text>
                  </Table.Td>
                  <Table.Td>
                    <Group gap="xs" wrap="nowrap">
                      {can.admin && (
                        <Tooltip label={data.canRollback ? t("snapshots.rollbackHint") : t("snapshots.rollbackOff")} multiline w={320}>
                          <span>
                            <Button size="compact-xs" variant="light" color="red" leftSection={<IconArrowBackUp size={12} />}
                              disabled={!data.canRollback || busy !== null} loading={busy === s.name}
                              onClick={() => rollback(s.name, s.createdAt)}>
                              {t("snapshots.rollback")}
                            </Button>
                          </span>
                        </Tooltip>
                      )}
                      <Tooltip label={t("snapshots.deleteHint")} multiline w={300}>
                        <span>
                          <Button size="compact-xs" variant="light" leftSection={<IconTrash size={12} />}
                            disabled={busy !== null} onClick={() => remove(s.name)}>
                            {t("snapshots.delete")}
                          </Button>
                        </span>
                      </Tooltip>
                    </Group>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}

        <Group justify="space-between">
          <Text size="xs" c="dimmed" maw={520}>{t("snapshots.explain")}</Text>
          <Button variant="default" onClick={onClose}>{t("common.close")}</Button>
        </Group>
      </Stack>
    </Modal>
  );
}
