import { useEffect, useState } from "react";
import { Alert, Badge, Button, Checkbox, Group, Loader, Modal, Stack, Table, Text } from "@mantine/core";
import { IconAlertTriangle, IconArrowUpCircle, IconCheck, IconCircleX } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, type OsInventoryRow, type UpgradeStarted } from "../api";
import { PreviewCell } from "./ReleasePreviewCell";
import { errorText } from "./ui";

type Phase = "pending" | "running" | "done" | "failed";

interface Progress {
  phase: Phase;
  message?: string;
}

/**
 * Release-Upgrade ausführen – der einzige Eingriff, nach dem ein Host nicht mehr hochkommen kann. Deshalb hier:
 * jeder Host wird einzeln abgehakt (nichts ist vorausgewählt), der Dialog sagt in Klartext was passiert, und der
 * Server legt je Host erst einen Snapshot an und wartet auf ihn, bevor überhaupt ein Job entsteht. Die Hosts laufen
 * einer nach dem anderen, damit jeder sein eigenes Ergebnis bekommt.
 *
 * Der Probelauf steht hier in einer eigenen Spalte: Er lässt sich an dieser Stelle noch starten, und sein Ergebnis
 * kommt in den Dialog, solange er offen ist (die Zeilen kommen aus den laufenden Daten der Seite).
 */
export function ReleaseUpgradeModal({ rows, openKey, onClose, onDone, previewWaiting, onPreview }: {
  rows: OsInventoryRow[] | null;
  /** Wechselt, wenn der Dialog für andere Hosts geöffnet wird: dann beginnt er von vorn. */
  openKey: string | null;
  onClose: () => void;
  onDone: () => void;
  previewWaiting: (row: OsInventoryRow) => boolean;
  onPreview: (row: OsInventoryRow) => void;
}) {
  const { t } = useTranslation();
  const [picked, setPicked] = useState<Set<string>>(new Set());
  const [progress, setProgress] = useState<Record<string, Progress>>({});
  const [running, setRunning] = useState(false);
  const [finished, setFinished] = useState(false);

  // Bei jedem Öffnen von vorn: nichts vorausgewählt, keine alten Ergebnisse.
  useEffect(() => {
    if (openKey !== null) {
      setPicked(new Set());
      setProgress({});
      setRunning(false);
      setFinished(false);
    }
  }, [openKey]);

  if (!rows) return null;

  const toggle = (hostId: string) =>
    setPicked((p) => {
      const next = new Set(p);
      if (!next.delete(hostId)) next.add(hostId);
      return next;
    });

  const start = async () => {
    setRunning(true);
    const selected = rows.filter((r) => picked.has(r.hostId));
    for (const row of selected) {
      setProgress((p) => ({ ...p, [row.hostId]: { phase: "running", message: t("osInventory.upgradeSnapshotting") } }));
      try {
        const result = await api.post<UpgradeStarted>(`/api/hosts/${row.hostId}/release-upgrade`, { target: row.targetName });
        setProgress((p) => ({ ...p, [row.hostId]: { phase: "done", message: t("osInventory.upgradeQueued", { snapshot: result.snapshot }) } }));
      } catch (e) {
        setProgress((p) => ({ ...p, [row.hostId]: { phase: "failed", message: errorText(e) } }));
      }
    }

    setRunning(false);
    setFinished(true);
    onDone();
  };

  const close = () => {
    if (running) return;
    onClose();
  };

  return (
    <Modal opened onClose={close} size="xl" closeOnClickOutside={!running} closeOnEscape={!running} withCloseButton={!running}
      title={<Text fw={800}>{t("osInventory.upgradeTitle")}</Text>}>
      <Stack gap="md">
        <Alert color="red" icon={<IconAlertTriangle size={18} />} title={t("osInventory.upgradeWarnTitle")}>
          {t("osInventory.upgradeWarnText")}
        </Alert>

        <Table>
          <Table.Thead>
            <Table.Tr>
              <Table.Th w={40} />
              <Table.Th>{t("jobs.colHost")}</Table.Th>
              <Table.Th>{t("osInventory.upgradeColPath")}</Table.Th>
              <Table.Th>{t("osInventory.colPreview")}</Table.Th>
              <Table.Th>{t("osInventory.upgradeColState")}</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((r) => {
              const state = progress[r.hostId];
              return (
                <Table.Tr key={r.hostId}>
                  <Table.Td>
                    <Checkbox checked={picked.has(r.hostId)} disabled={running || finished} onChange={() => toggle(r.hostId)}
                      aria-label={t("osInventory.upgradeConfirmHost", { host: r.host })} />
                  </Table.Td>
                  <Table.Td>
                    <Text size="sm" fw={600}>{r.host}</Text>
                    <Text size="xs" c="dimmed">{r.site} · {r.os}</Text>
                  </Table.Td>
                  <Table.Td>
                    <Text size="sm">{(r.codename ?? r.versionId ?? "?") + " → " + r.targetName}</Text>
                    <Text size="xs" c="dimmed">
                      {[
                        r.method !== "none" ? t(`release.method_${r.method}`) : null,
                        r.warnings > 0 ? t("releaseReport.warnings", { count: r.warnings }) : null,
                      ].filter(Boolean).join(" · ")}
                    </Text>
                  </Table.Td>
                  <Table.Td>
                    <PreviewCell row={r} waiting={previewWaiting(r)} disabled={running} onStart={() => onPreview(r)} />
                  </Table.Td>
                  <Table.Td>
                    {!state ? (
                      <Text size="xs" c="dimmed">–</Text>
                    ) : (
                      <Group gap={6} wrap="nowrap" align="flex-start">
                        {state.phase === "running" && <Loader size="xs" />}
                        {state.phase === "done" && <IconCheck size={14} color="var(--mantine-color-teal-6)" />}
                        {state.phase === "failed" && <IconCircleX size={14} color="var(--mantine-color-red-6)" />}
                        <Text size="xs" c={state.phase === "failed" ? "red" : "dimmed"} maw={340}>{state.message}</Text>
                      </Group>
                    )}
                  </Table.Td>
                </Table.Tr>
              );
            })}
          </Table.Tbody>
        </Table>

        <Group justify="space-between">
          <Badge size="sm" color={picked.size > 0 ? "red" : "gray"}>
            {t("osInventory.upgradePicked", { count: picked.size, total: rows.length })}
          </Badge>
          <Group gap="sm">
            <Button variant="default" onClick={close} disabled={running}>
              {finished ? t("common.close") : t("common.cancel")}
            </Button>
            {!finished && (
              <Button color="red" leftSection={<IconArrowUpCircle size={16} />} loading={running} disabled={picked.size === 0}
                onClick={() => void start()}>
                {t("osInventory.upgradeStart", { count: picked.size })}
              </Button>
            )}
          </Group>
        </Group>
      </Stack>
    </Modal>
  );
}
