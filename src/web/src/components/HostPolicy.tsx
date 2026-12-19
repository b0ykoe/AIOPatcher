import { Badge, Card, Center, Code, Group, SimpleGrid, Stack, Text, Tooltip } from "@mantine/core";
import { IconCircleCheck, IconCircleMinus, IconCircleX, IconShieldLock } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import type { AgentPolicyReport } from "../api";
import { PERMISSIONS, PermissionIcon, permissionState, policyCommand, type PermissionHost, type PermissionKey } from "./HostPermissions";
import { CardTitle } from "./ui";

type BoolKey = Exclude<keyof AgentPolicyReport, "allowPatch" | "disabledModules" | "composeRoot">;

/** Standardwerte der policy.json: Was ab Werk an ist und hier abweicht, zeigt die Liste als Badge. */
const DEFAULTS: Record<BoolKey, boolean> = {
  allowReboot: true,
  allowSelfUpdate: true,
  allowAppUpdates: true,
  trustServerUpdates: true,
  allowSystemChanges: false,
  allowSourceFixes: true,
  allowAutoUpdateChanges: true,
  allowMonitoringChanges: false,
  allowServerUpdate: false,
  allowUpdateRecipes: false,
  allowContainerManagement: false,
  allowComposeEdit: false,
  allowUpdateFixes: false,
  allowReleaseUpgrade: false,
};

const ORDER: BoolKey[] = [
  "allowReboot", "allowSystemChanges", "allowMonitoringChanges", "allowAutoUpdateChanges", "allowAppUpdates",
  "allowUpdateRecipes", "allowContainerManagement", "allowComposeEdit", "allowUpdateFixes", "allowReleaseUpgrade", "allowSourceFixes", "allowSelfUpdate",
  "trustServerUpdates", "allowServerUpdate",
];

const isPermission = (key: BoolKey): key is PermissionKey => PERMISSIONS.some((p) => p.key === key);

/**
 * Host-Liste: was der Host gegenüber dem Standard einschränkt (orange, selten). Rechte, die ab Werk aus sind und die ein
 * Host zusätzlich freigibt, stehen als Icon-Reihe da (PermissionIcons).
 */
export function PolicyBadges({ policy }: { policy: AgentPolicyReport | null | undefined }) {
  const { t } = useTranslation();
  if (!policy) return null;
  const badges: { key: string; label: string; color: string }[] = [];
  if (policy.allowPatch === "Security") badges.push({ key: "patch", label: t("hostPolicy.short.securityOnly"), color: "orange" });
  if (policy.allowPatch === "None") badges.push({ key: "patch", label: t("hostPolicy.short.noPatch"), color: "orange" });
  for (const key of ORDER) {
    if (isPermission(key) || policy[key] !== false) continue;
    badges.push({ key, label: t(`hostPolicy.short.${key}`), color: "orange" });
  }
  if (badges.length === 0) return null;
  return (
    <>
      {badges.map((b) => (
        <Tooltip key={b.key} label={t("hostPolicy.badgeHint")} withArrow>
          <Badge size="sm" color={b.color} leftSection={<IconShieldLock size={11} />}>{b.label}</Badge>
        </Tooltip>
      ))}
    </>
  );
}

/** Host-Seite → Einstellungen: alle Werte der lokalen policy.json, wie der Agent sie meldet. */
export function HostPolicyCard({ host }: { host: PermissionHost }) {
  const { t } = useTranslation();
  const { policy } = host;
  const example = policyCommand("allowReboot", false, host.osFamily, host.agentVersion);
  const icon = (value: boolean | null | undefined) =>
    value == null ? <IconCircleMinus size={16} opacity={0.5} />
      : value ? <IconCircleCheck size={16} color="var(--mantine-color-teal-4)" />
        : <IconCircleX size={16} color="var(--mantine-color-orange-4)" />;

  return (
    <Card>
      <CardTitle icon={<IconShieldLock size={18} />} description={t("hostPolicy.intro")}>{t("hostPolicy.title")}</CardTitle>
      {!policy ? (
        <Text size="sm" c="dimmed">{t("hostPolicy.notReported")}</Text>
      ) : (
        <Stack gap="sm">
          <Group gap="xs">
            <Text size="sm" fw={600}>{t("hostPolicy.allowPatch")}:</Text>
            <Badge color={policy.allowPatch === "All" ? "teal" : "orange"}>{t(`hostPolicy.patch.${policy.allowPatch}`)}</Badge>
          </Group>
          <SimpleGrid cols={{ base: 1, sm: 2, lg: 3 }} spacing="xs" verticalSpacing={6}>
            {ORDER.map((key) => (
              <Group key={key} gap={6} wrap="nowrap">
                {/* Rechte, die ab Werk aus sind: dieselben Icons wie in der Host-Liste (22 px breit, die Häkchen ebenso) */}
                {isPermission(key)
                  ? <PermissionIcon permission={key} state={permissionState(key, host).state} label={t(`hostPolicy.state.${permissionState(key, host).state}`)} />
                  : <Center w={22} style={{ flexShrink: 0 }}>{icon(policy[key])}</Center>}
                <Text size="sm" c={policy[key] == null || (isPermission(key) && permissionState(key, host).state === "unavailable") ? "dimmed" : undefined}>{t(`hostPolicy.keys.${key}`)}</Text>
                {policy[key] != null && policy[key] !== DEFAULTS[key] && <Badge size="xs" color="gray" style={{ flexShrink: 0 }}>{t("hostPolicy.changed")}</Badge>}
              </Group>
            ))}
          </SimpleGrid>
          {(policy.disabledModules?.length ?? 0) > 0 && (
            <Text size="sm">{t("hostPolicy.disabledModules")}: {policy.disabledModules!.join(", ")}</Text>
          )}
          <Text size="xs" c="dimmed">
            {example.file ? t("hostPolicy.changeLite") : t("hostPolicy.change")} <Code fz="xs">{example.file ?? example.code}</Code>
          </Text>
        </Stack>
      )}
    </Card>
  );
}
