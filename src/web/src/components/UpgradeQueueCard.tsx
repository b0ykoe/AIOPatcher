import { Link } from "react-router";
import { Anchor, Badge, Button, Card, Group, Loader, Stack, Table, Text } from "@mantine/core";
import { IconListCheck, IconTrash } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type UpgradeQueueRow, type UpgradeQueueStatus } from "../api";
import { CardTitle, confirmAction, notifyError, notifySuccess } from "./ui";

const color: Record<UpgradeQueueStatus, string> = {
  Waiting: "gray",
  Snapshotting: "violet",
  Running: "blue",
  Succeeded: "teal",
  Failed: "red",
  Skipped: "yellow",
  Cancelled: "gray",
  Expired: "orange",
};

/**
 * Die Upgrade-Schlange: Der Server arbeitet sie Host für Host ab (Snapshot, warten, Job, Ergebnis abwarten), hier
 * steht, wo er gerade ist. Wartende Hosts kann ein Admin wieder herausnehmen; was schon läuft, bleibt – den Job
 * bricht man auf seiner Seite ab.
 */
export function UpgradeQueueCard({ queue, canAdmin, onChanged }: {
  queue: UpgradeQueueRow[];
  canAdmin: boolean;
  onChanged: () => void;
}) {
  const { t } = useTranslation();
  if (queue.length === 0) return null;

  const waiting = queue.filter((i) => i.canCancel);
  const open = queue.filter((i) => i.finishedAt === null);

  const cancel = (row?: UpgradeQueueRow) =>
    confirmAction({
      title: row ? t("queue.cancelTitle", { host: row.host }) : t("queue.cancelAllTitle", { count: waiting.length }),
      message: t("queue.cancelText"),
      confirmLabel: t("queue.cancel"),
      onConfirm: async () => {
        try {
          const r = await api.delete<{ cancelled: number }>(row ? `/api/release-upgrades/${row.id}` : "/api/release-upgrades");
          notifySuccess(t("queue.cancelled", { count: r.cancelled }));
          onChanged();
        } catch (e) {
          notifyError(e);
        }
      },
    });

  return (
    <Card p={0}>
      <CardTitle
        inset
        icon={<IconListCheck size={18} />}
        badge={<Badge size="sm" color={open.length > 0 ? "blue" : "gray"}>{t("queue.openCount", { count: open.length })}</Badge>}
        description={t("queue.description")}
        actions={canAdmin && waiting.length > 0 && (
          <Button size="compact-xs" variant="light" color="red" leftSection={<IconTrash size={12} />} onClick={() => cancel()}>
            {t("queue.cancelAll")}
          </Button>
        )}
      >
        {t("queue.title")}
      </CardTitle>
      <Table.ScrollContainer minWidth={860}>
        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>{t("jobs.colHost")}</Table.Th>
              <Table.Th>{t("osInventory.upgradeColPath")}</Table.Th>
              <Table.Th>{t("jobs.colStatus")}</Table.Th>
              <Table.Th>{t("queue.colWhen")}</Table.Th>
              <Table.Th>{t("jobs.colResult")}</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {queue.map((row) => (
              <Table.Tr key={row.id}>
                <Table.Td>
                  {row.hostId
                    ? <Anchor component={Link} to={`/hosts/${row.hostId}`} size="sm" fw={600}>{row.host}</Anchor>
                    : <Text size="sm" fw={600}>{row.host}</Text>}
                </Table.Td>
                <Table.Td>
                  <Text size="sm">→ {row.target}</Text>
                  {row.snapshot && <Text size="xs" c="dimmed" ff="monospace">{row.snapshot}</Text>}
                </Table.Td>
                <Table.Td>
                  <Group gap={6} wrap="nowrap">
                    {(row.status === "Snapshotting" || row.status === "Running") && <Loader size="xs" />}
                    <Badge size="sm" color={color[row.status]}>{t(`queue.status_${row.status}`)}</Badge>
                  </Group>
                </Table.Td>
                <Table.Td>
                  <Text size="xs">
                    {row.finishedAt
                      ? formatRelative(row.finishedAt)
                      : row.startAfter
                        ? t("queue.from", { date: formatDateTime(row.startAfter) })
                        : t("queue.asap")}
                  </Text>
                  {!row.finishedAt && row.notAfter && (
                    <Text size="xs" c="dimmed">{t("queue.until", { date: formatDateTime(row.notAfter) })}</Text>
                  )}
                </Table.Td>
                <Table.Td>
                  <Group gap={6} wrap="nowrap" align="flex-start">
                    <Text size="xs" c={row.status === "Failed" ? "red" : "dimmed"} maw={420}>{row.message ?? "–"}</Text>
                    {row.jobId && <Anchor component={Link} to={`/jobs/${row.jobId}`} size="xs">{t("queue.showJob")}</Anchor>}
                  </Group>
                </Table.Td>
                <Table.Td>
                  {canAdmin && row.canCancel && (
                    <Button size="compact-xs" variant="subtle" color="red" onClick={() => cancel(row)}>{t("queue.cancel")}</Button>
                  )}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      <Stack gap={0} px="md" py="sm">
        <Text size="xs" c="dimmed">{t("queue.explain")}</Text>
      </Stack>
    </Card>
  );
}
