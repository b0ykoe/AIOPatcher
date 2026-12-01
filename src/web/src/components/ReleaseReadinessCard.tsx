import { Badge, Button, Card, Group, Stack, Text, Tooltip } from "@mantine/core";
import { IconArrowUpCircle, IconCircleCheck, IconRefresh, IconVersions } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatRelative, type ReadinessSeverity, type ReleaseReadiness } from "../api";
import { useCan } from "../App";
import { CardTitle, notifyError, notifySuccess } from "./ui";

const severityColor: Record<ReadinessSeverity, string> = {
  Blocker: "red",
  Warning: "orange",
  Info: "gray",
};

/** Das nächste Release ist eine Vorabversion (Debian testing, Ubuntu-Entwicklungsversion); nur im Kanal "prerelease". */
export function PrereleaseBadge() {
  const { t } = useTranslation();
  return (
    <Tooltip label={t("release.prereleaseHint")} multiline w={300}>
      <Badge size="sm" color="orange">{t("release.prerelease")}</Badge>
    </Tooltip>
  );
}

/**
 * Bereitschaft für das nächste Distro-Release (Debian/Ubuntu). Zeigt nur an: AIOPatcher führt das Upgrade nicht aus,
 * es sagt, was vorher noch zu tun ist. Blocker heißt "so würde es scheitern", Hinweis heißt "jemand muss entscheiden".
 */
export function ReleaseReadinessCard({ hostId, release, onChanged }: { hostId: string; release: ReleaseReadiness | null; onChanged: () => void }) {
  const { t } = useTranslation();
  const can = useCan();
  if (!release) return null;

  const blockers = release.findings.filter((f) => f.severity === "Blocker");
  const ready = release.upgradeAvailable && blockers.length === 0;

  const recheck = async () => {
    try {
      await api.post(`/api/hosts/${hostId}/release-check`);
      notifySuccess(t("release.recheckQueued"));
      onChanged();
    } catch (e) {
      notifyError(e);
    }
  };

  const badge = release.upgradeAvailable ? (
    <Group gap="xs" wrap="nowrap">
      <Badge size="sm" color={blockers.length > 0 ? "orange" : "blue"}>{release.targetName}</Badge>
      {release.targetIsPrerelease && <PrereleaseBadge />}
    </Group>
  ) : (
    <Badge size="sm" color="gray">{t("release.newest")}</Badge>
  );

  return (
    <Card>
      <CardTitle icon={<IconVersions size={16} />} badge={badge}
        actions={can.operate && (
          <Button size="compact-xs" variant="light" leftSection={<IconRefresh size={12} />} onClick={() => void recheck()}>
            {t("release.recheck")}
          </Button>
        )}>
        {t("release.title")}
      </CardTitle>

      <Stack gap="sm">
        <Text size="sm">
          {release.upgradeAvailable
            ? t("release.available", { current: release.codename ?? release.versionId ?? "?", target: release.targetName })
            : t("release.upToDate", { current: release.codename ?? release.versionId ?? "?" })}
          {release.method !== "none" && <Text span size="sm" c="dimmed"> · {t(`release.method_${release.method}`)}</Text>}
        </Text>

        {ready && (
          <Group gap={6} wrap="nowrap">
            <IconArrowUpCircle size={16} color="var(--mantine-color-teal-6)" />
            <Text size="sm" c="teal" fw={600}>{t("release.ready")}</Text>
          </Group>
        )}
        {release.upgradeAvailable && blockers.length > 0 && (
          <Group gap={6} wrap="nowrap">
            <Text size="sm" c="red" fw={600}>{t("release.blocked", { count: blockers.length })}</Text>
          </Group>
        )}
        {!release.upgradeAvailable && release.findings.length === 0 && (
          <Group gap={6} wrap="nowrap">
            <IconCircleCheck size={16} color="var(--mantine-color-teal-6)" />
            <Text size="sm" c="dimmed">{t("release.nothingToDo")}</Text>
          </Group>
        )}

        {release.findings.length > 0 && (
          <Stack gap="xs">
            {release.findings.map((finding, index) => (
              <div key={`${finding.code}-${index}`}>
                <Group gap="xs" wrap="nowrap" align="baseline">
                  <Badge size="sm" color={severityColor[finding.severity]}>{t(`release.severity_${finding.severity}`)}</Badge>
                  <Text size="sm" fw={600}>{t(`release.finding_${finding.code}`, { defaultValue: finding.code })}</Text>
                </Group>
                {finding.detail && <Text size="xs" c="dimmed" mt={2}>{finding.detail}</Text>}
              </div>
            ))}
          </Stack>
        )}

        <Text size="xs" c="dimmed">{t("release.checkedAt", { when: formatRelative(release.checkedAtUtc) })} · {t("release.readOnly")}</Text>
      </Stack>
    </Card>
  );
}
