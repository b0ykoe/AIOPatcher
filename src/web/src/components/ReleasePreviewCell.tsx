import { Badge, Button, Group, Loader, Stack, Text, Tooltip } from "@mantine/core";
import { IconTestPipe } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { formatRelative, type OsInventoryRow, type QuickActionReason, type ReleasePreview } from "../api";
import { formatBytes } from "./ContainerManager";

/**
 * Probelauf eines Hosts in einer Tabellenzeile: entweder der Knopf, der ihn anfordert, oder das Ergebnis des
 * letzten. In der Zeile stehen nur die Zahlen, die eine Entscheidung tragen; alles Weitere (entfallende Pakete,
 * Meldungen von apt, die Quellen und ob sie das neue Release schon anbieten) steht im Tooltip.
 *
 * Rot ist die Farbe für Fremdquellen, die auf dem alten Release stehen: an ihnen bricht der Upgrade ab, und sie
 * sind die einzige Arbeit, die jemand vorher von Hand machen muss.
 */
export function PreviewCell({ row, waiting, disabled, onStart }: {
  row: OsInventoryRow;
  /** Angefordert, aber das Ergebnis ist noch nicht da. */
  waiting: boolean;
  disabled: boolean;
  onStart: () => void;
}) {
  const { t } = useTranslation();
  const preview = row.preview;
  const action = row.previewAction;

  // Beim Weg des Hosts den Weg benennen: „Ubuntu lässt sich nicht durchrechnen" liest sich sonst wie „Ubuntu lässt
  // sich nicht upgraden", und genau das stimmt nicht – do-release-upgrade kennt nur keinen Probelauf.
  const methodText = () =>
    row.method === "do-release-upgrade" ? t("osInventory.previewReason_ubuntu")
      : row.method === "proxmox" ? t("osInventory.previewReason_proxmox")
        : row.method === "windows" ? t("osInventory.previewReason_windows")
          : t("osInventory.previewReason_method");

  // Nur diese vier Gründe kann der Probelauf haben (siehe PreviewAction auf dem Server).
  const reasonText = (reason: QuickActionReason | null) =>
    reason === "featureOff" ? t("osInventory.previewReason_featureOff")
      : reason === "method" ? methodText()
        : reason === "agent" ? t("osInventory.previewReason_agent")
          : t("osInventory.previewReason_notReady");

  if (waiting) {
    return (
      <Group gap={6} wrap="nowrap">
        <Loader size="xs" />
        <Text size="xs" c="dimmed">{t("osInventory.previewWaiting")}</Text>
      </Group>
    );
  }

  // Ohne nächstes Release gibt es nichts durchzurechnen: dann auch keinen grauen Knopf, der Fragen aufwirft.
  if (!preview && !action.available && action.reason === "notReady") {
    return <Text size="xs" c="dimmed">–</Text>;
  }

  // Auf diesem Weg wird es auch später keinen Probelauf geben. Ein Knopf, der nie angeht, sieht aus wie ein
  // Defekt – der Strich sagt dasselbe, und warum es so ist, steht im Tooltip.
  if (!preview && !action.available && action.reason === "method") {
    return (
      <Tooltip label={methodText()} multiline w={320}>
        <Text size="xs" c="dimmed">–</Text>
      </Tooltip>
    );
  }

  const button = (
    <Tooltip label={action.available ? t("osInventory.previewHint") : reasonText(action.reason)} multiline w={320}>
      <span>
        <Button size="compact-xs" variant="light" leftSection={<IconTestPipe size={12} />}
          disabled={!action.available || disabled} onClick={onStart}>
          {preview ? t("osInventory.previewAgain") : t("osInventory.preview")}
        </Button>
      </span>
    </Tooltip>
  );

  if (!preview) {
    return button;
  }

  if (!preview.ran) {
    return (
      <Stack gap={4}>
        <Tooltip label={preview.problem ?? t("osInventory.previewNone")} multiline w={360}>
          <Badge size="sm" variant="outline" color="gray">{t("osInventory.previewNone")}</Badge>
        </Tooltip>
        {action.available && button}
      </Stack>
    );
  }

  const changes = preview.upgraded + preview.installed;
  const color = preview.blocking.length > 0 ? "red" : preview.problems.length > 0 ? "orange" : "teal";

  return (
    <Stack gap={4}>
      <Tooltip label={<Details preview={preview} codename={row.codename} />} multiline w={420} openDelay={150}>
        <Group gap={6} wrap="nowrap">
          <Badge size="sm" color={color}>{t("osInventory.previewChanges", { count: changes })}</Badge>
          {preview.removed > 0 && <Badge size="sm" variant="outline" color="orange">{t("osInventory.previewRemoved", { count: preview.removed })}</Badge>}
        </Group>
      </Tooltip>
      <Text size="xs" c="dimmed">
        {[
          preview.downloadBytes > 0 ? formatBytes(preview.downloadBytes) : null,
          preview.blocking.length > 0 ? t("osInventory.previewBlocking", { count: preview.blocking.length }) : null,
          formatRelative(preview.checkedAt),
        ].filter(Boolean).join(" · ")}
      </Text>
      {action.available && button}
    </Stack>
  );
}

/** Einzelheiten des Probelaufs für den Tooltip. */
function Details({ preview, codename }: { preview: ReleasePreview; codename: string | null }) {
  const { t } = useTranslation();
  return (
    <Stack gap={4}>
      <Text size="xs" fw={700}>{t("osInventory.previewDetailTitle", { target: preview.targetName ?? "?" })}</Text>
      <Text size="xs">
        {t("osInventory.previewDetailCounts", {
          upgraded: preview.upgraded, installed: preview.installed, removed: preview.removed,
          kept: preview.keptBack < 0 ? 0 : preview.keptBack,
        })}
      </Text>
      {(preview.downloadBytes > 0 || preview.diskBytes !== 0) && (
        <Text size="xs">
          {[
            preview.downloadBytes > 0 ? t("osInventory.previewDetailDownload", { size: formatBytes(preview.downloadBytes) }) : null,
            preview.diskBytes > 0
              ? t("osInventory.previewDetailDisk", { size: formatBytes(preview.diskBytes) })
              : preview.diskBytes < 0 ? t("osInventory.previewDetailFreed", { size: formatBytes(-preview.diskBytes) }) : null,
          ].filter(Boolean).join(" · ")}
        </Text>
      )}
      {preview.removedPackages.length > 0 && (
        <Text size="xs">
          {t("osInventory.previewDetailRemoved", { packages: preview.removedPackages.slice(0, 12).join(", ") })}
          {preview.removedPackages.length > 12 ? " …" : ""}
        </Text>
      )}
      {preview.blocking.length > 0 && (
        <>
          <Text size="xs" fw={700}>{t("osInventory.previewDetailBlocking", { codename: codename ?? "?" })}</Text>
          {preview.blocking.slice(0, 6).map((source) => (
            <Text key={source.source} size="xs">
              • {source.source} – {source.available === true
                ? t("osInventory.previewSourceReady", { suite: source.targetSuite })
                : source.available === false
                  ? t("osInventory.previewSourceMissing", { suite: source.targetSuite })
                  : t("osInventory.previewSourceUnknown")}
            </Text>
          ))}
        </>
      )}
      {preview.problems.map((problem) => (
        <Text key={problem} size="xs" c="orange.3">{problem}</Text>
      ))}
    </Stack>
  );
}
