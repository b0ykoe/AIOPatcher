import { useEffect, useState } from "react";
import { Alert, Badge, Button, Checkbox, Group, Modal, Radio, Select, Stack, Table, Text, TextInput } from "@mantine/core";
import { IconAlertTriangle, IconArrowUpCircle } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, fromLocalInput, toLocalInput, type OsInventoryRow, type QueuedUpgrades } from "../api";
import { PreviewCell } from "./ReleasePreviewCell";
import { notifyError, reportBulk } from "./ui";

/**
 * Release-Upgrade einreihen – der einzige Eingriff, nach dem ein Host nicht mehr hochkommen kann. Deshalb hier:
 * jeder Host wird einzeln abgehakt (nichts ist vorausgewählt), und der Dialog sagt in Klartext, was passiert.
 * <p>
 * Ausgeführt wird nichts im Browser: Der Server stellt die Hosts in eine Schlange und arbeitet sie einer nach dem
 * anderen ab (Snapshot, warten, Job, Ergebnis abwarten). Der Dialog kann also zu, der Rechner auch – und auf Wunsch
 * beginnt die Reihe erst zu einem Zeitpunkt, der gerade passt.
 * </p>
 * <p>
 * Der Probelauf steht hier in einer eigenen Spalte: Er lässt sich an dieser Stelle noch starten, und sein Ergebnis
 * kommt in den Dialog, solange er offen ist (die Zeilen kommen aus den laufenden Daten der Seite).
 * </p>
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
  const [later, setLater] = useState(false);
  const [at, setAt] = useState("");
  const [hours, setHours] = useState("4");
  const [busy, setBusy] = useState(false);

  // Bei jedem Öffnen von vorn: nichts vorausgewählt, Beginn „sofort“, Zeitraum vier Stunden.
  useEffect(() => {
    if (openKey !== null) {
      setPicked(new Set());
      setLater(false);
      setHours("4");
      setBusy(false);
      // Vorbelegung für „später“: heute Abend um 22 Uhr, und wenn das vorbei ist, morgen.
      const evening = new Date();
      evening.setHours(22, 0, 0, 0);
      if (evening.getTime() < Date.now()) evening.setDate(evening.getDate() + 1);
      setAt(toLocalInput(evening));
    }
  }, [openKey]);

  if (!rows) return null;

  const toggle = (hostId: string) =>
    setPicked((p) => {
      const next = new Set(p);
      if (!next.delete(hostId)) next.add(hostId);
      return next;
    });

  const queue = async () => {
    setBusy(true);
    try {
      const startAfter = later && at ? fromLocalInput(at) : null;
      const from = startAfter ? new Date(startAfter).getTime() : Date.now();
      const notAfter = hours === "" ? null : new Date(from + Number(hours) * 3600000).toISOString();
      const result = await api.post<QueuedUpgrades>("/api/release-upgrades", {
        hosts: rows.filter((r) => picked.has(r.hostId)).map((r) => ({ hostId: r.hostId, target: r.targetName })),
        startAfter,
        notAfter,
      });
      reportBulk(
        result.queued > 0 ? t("osInventory.upgradeQueued", { count: result.queued }) : t("osInventory.upgradeNoneQueued"),
        result.queued,
        result.skipped.map((s) => ({ hostName: s.host, reason: s.reason })),
      );
      onDone();
      onClose();
    } catch (e) {
      notifyError(e);
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened onClose={onClose} size="xl" closeOnClickOutside={!busy} closeOnEscape={!busy} withCloseButton={!busy}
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
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((r) => (
              <Table.Tr key={r.hostId}>
                <Table.Td>
                  <Checkbox checked={picked.has(r.hostId)} disabled={busy} onChange={() => toggle(r.hostId)}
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
                  <PreviewCell row={r} waiting={previewWaiting(r)} disabled={busy} onStart={() => onPreview(r)} />
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>

        {/* Wann: sofort oder zu einem Zeitpunkt. Der Zeitraum sagt, wie lange noch neue Hosts begonnen werden. */}
        <Stack gap="xs">
          <Radio.Group value={later ? "later" : "now"} onChange={(v) => setLater(v === "later")} label={t("osInventory.upgradeWhen")}>
            <Group gap="lg" mt={6}>
              <Radio value="now" label={t("osInventory.upgradeNow")} disabled={busy} />
              <Radio value="later" label={t("osInventory.upgradeLater")} disabled={busy} />
            </Group>
          </Radio.Group>
          <Group grow align="flex-start">
            {later && (
              <TextInput type="datetime-local" label={t("osInventory.upgradeAt")} value={at} disabled={busy}
                onChange={(e) => setAt(e.currentTarget.value)} />
            )}
            <Select
              label={t("osInventory.upgradeWindow")}
              description={t("osInventory.upgradeWindowHint")}
              value={hours}
              onChange={(v) => setHours(v ?? "")}
              allowDeselect={false}
              disabled={busy}
              data={[
                { value: "2", label: t("osInventory.upgradeHours", { count: 2 }) },
                { value: "4", label: t("osInventory.upgradeHours", { count: 4 }) },
                { value: "8", label: t("osInventory.upgradeHours", { count: 8 }) },
                { value: "", label: t("osInventory.upgradeNoEnd") },
              ]}
            />
          </Group>
          <Text size="xs" c="dimmed">{t("osInventory.upgradeQueueExplain")}</Text>
        </Stack>

        <Group justify="space-between">
          <Badge size="sm" color={picked.size > 0 ? "red" : "gray"}>
            {t("osInventory.upgradePicked", { count: picked.size, total: rows.length })}
          </Badge>
          <Group gap="sm">
            <Button variant="default" onClick={onClose} disabled={busy}>{t("common.cancel")}</Button>
            <Button color="red" leftSection={<IconArrowUpCircle size={16} />} loading={busy}
              disabled={picked.size === 0 || (later && !at)} onClick={() => void queue()}>
              {t("osInventory.upgradeStart", { count: picked.size })}
            </Button>
          </Group>
        </Group>
      </Stack>
    </Modal>
  );
}
