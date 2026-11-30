import { Anchor, Badge, Group, HoverCard, Stack, Text } from "@mantine/core";
import { useTranslation } from "react-i18next";
import { Link } from "react-router";
import type { UpdateItem } from "../api";
import { cvssColor, epssColor, pct } from "../severity";

/** Bewertung (CVSS, KEV, EPSS) und die CVE-Liste (beim Überfahren) für ein Update. */
export function CveCell({ update }: { update: UpdateItem }) {
  const { t } = useTranslation();
  const cves = update.cves ? update.cves.split(",") : [];

  if (update.cves === null) {
    return <Text size="xs" c="dimmed">…</Text>;
  }

  if (cves.length === 0) {
    return <Text size="xs" c="dimmed">–</Text>;
  }

  const epss = update.maxEpss;
  const cvss = update.maxCvss;

  return (
    <HoverCard width={320} shadow="md" withinPortal openDelay={150}>
      <HoverCard.Target>
        <Group gap="xs" wrap="nowrap" style={{ cursor: "help" }}>
          {cvss !== null && (
            <Badge size="sm" color={cvssColor(cvss)}>
              CVSS {cvss.toFixed(1)}
            </Badge>
          )}
          {update.isKev && (
            <Badge size="sm" color="red" variant="filled">
              KEV
            </Badge>
          )}
          {epss !== null && (
            <Badge size="sm" color={epssColor(epss)}>
              EPSS {pct(epss)}
            </Badge>
          )}
          <Text size="xs" c="dimmed">
            {t("security.cveCount", { count: cves.length })}
          </Text>
        </Group>
      </HoverCard.Target>
      <HoverCard.Dropdown>
        <Stack gap="xs">
          <Text size="xs" c="dimmed">
            {update.isKev ? t("security.kevHint") : t("security.cveHint")}
          </Text>
          <Group gap="xs">
            {cves.slice(0, 40).map((cve) => (
              <Anchor key={cve} component={Link} to={`/cves/${cve}`} size="xs" ff="monospace">
                {cve}
              </Anchor>
            ))}
            {cves.length > 40 && <Text size="xs">… +{cves.length - 40}</Text>}
          </Group>
        </Stack>
      </HoverCard.Dropdown>
    </HoverCard>
  );
}
