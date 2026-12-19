import { useCallback, useEffect, useRef, useState, type KeyboardEvent, type PointerEvent } from "react";
import { ActionIcon, Badge, Box, Code, CopyButton, Group, Popover, Stack, Text, Tooltip, UnstyledButton } from "@mantine/core";
import {
  IconAdjustments,
  IconArrowUpCircle,
  IconBrandDocker,
  IconCheck,
  IconCopy,
  IconFilePencil,
  IconMinus,
  IconPackageImport,
  IconRadar,
  IconScript,
  IconServerBolt,
  type TablerIcon,
} from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import type { HostSummary, OsFamily } from "../api";

/** Rechte, die ab Werk aus sind und die jeder Host selbst freigibt. Reihenfolge und Icons sind überall gleich. */
export const PERMISSIONS = [
  { key: "allowSystemChanges", icon: IconAdjustments },
  { key: "allowMonitoringChanges", icon: IconRadar },
  { key: "allowContainerManagement", icon: IconBrandDocker },
  { key: "allowComposeEdit", icon: IconFilePencil },
  { key: "allowUpdateRecipes", icon: IconScript },
  { key: "allowUpdateFixes", icon: IconPackageImport },
  { key: "allowReleaseUpgrade", icon: IconArrowUpCircle },
  { key: "allowServerUpdate", icon: IconServerBolt },
] as const satisfies readonly { key: string; icon: TablerIcon }[];

export type PermissionKey = (typeof PERMISSIONS)[number]["key"];

/** on/off = gemeldet; unknown = nicht gemeldet; unavailable = gibt es auf diesem System oder mit diesem Agent nicht. */
export type PermissionState = "on" | "off" | "unknown" | "unavailable";
type UnavailableReason = "linuxOnly" | "windowsOnly" | "proxmox" | "lite";

export type PermissionHost = Pick<HostSummary, "name" | "policy" | "osFamily" | "osName" | "agentVersion">;

/** Docker, aiopatcher-update und das Release-Upgrade gibt es im Agent nur unter Linux. */
const LINUX_ONLY: PermissionKey[] = ["allowContainerManagement", "allowComposeEdit", "allowUpdateRecipes", "allowReleaseUpgrade", "allowServerUpdate"];

const isLite = (agentVersion: string | null) => agentVersion?.endsWith("-lite") ?? false;

export function permissionState(key: PermissionKey, host: PermissionHost): { state: PermissionState; reason?: UnavailableReason } {
  if (host.osFamily === "Windows" && LINUX_ONLY.includes(key)) return { state: "unavailable", reason: "linuxOnly" };
  if (host.osFamily === "Linux" && key === "allowUpdateFixes") return { state: "unavailable", reason: "windowsOnly" };
  if (key === "allowReleaseUpgrade" && host.osName?.startsWith("Proxmox")) return { state: "unavailable", reason: "proxmox" };
  const value = host.policy?.[key];
  if (value != null) return { state: value ? "on" : "off" };
  // Der Lite-Agent kennt davon nur die Monitoring-Clients; den Rest kann er nicht, auch nicht nach einem Update.
  if (isLite(host.agentVersion) && key !== "allowMonitoringChanges") return { state: "unavailable", reason: "lite" };
  return { state: "unknown" };
}

/** Was man auf dem Host ausführt bzw. in die policy.json schreibt (Lite-Agent: kein Befehl "policy set"). */
export function policyCommand(key: string, value: boolean, os: OsFamily, agentVersion: string | null): { code: string; file?: string } {
  if (isLite(agentVersion)) {
    return {
      code: `"${key}": ${value}`,
      file: os === "Windows" ? "C:\\ProgramData\\AIOPatcher\\Agent\\policy.json" : "/var/lib/aiopatcher-agent/policy.json",
    };
  }
  return {
    code: os === "Windows"
      ? `& "$env:ProgramFiles\\AIOPatcher\\aiopatcher-agent.exe" policy set ${key} ${value}`
      : `sudo aiopatcher-agent policy set ${key} ${value}`,
  };
}

/** Ein Icon in seinem Zustand (Aussehen: app.css .perm). Mit label steht der Zustand auch für Screenreader da. */
export function PermissionIcon({ permission, state, label }: { permission: PermissionKey; state: PermissionState; label?: string }) {
  const Icon = state === "unavailable" ? IconMinus : PERMISSIONS.find((p) => p.key === permission)!.icon;
  return (
    <span className="perm" data-state={state} {...(label ? { role: "img", "aria-label": label } : { "aria-hidden": true })}>
      <Icon size={state === "unavailable" ? 10 : 14} stroke={state === "on" ? 2.2 : 1.8} />
      {state === "unknown" && <span className="perm-mark">?</span>}
    </span>
  );
}

const STATE_COLOR: Record<PermissionState, string> = { on: "blue", off: "gray", unknown: "gray", unavailable: "gray" };

/** Inhalt des Hinweises: was das Recht erlaubt, ob es an ist und wie man es auf dem Host einschaltet. */
function PermissionDetails({ permission, host }: { permission: PermissionKey; host: PermissionHost }) {
  const { t } = useTranslation();
  const { state, reason } = permissionState(permission, host);
  const command = policyCommand(permission, true, host.osFamily, host.agentVersion);
  return (
    <Stack gap={6}>
      <Group justify="space-between" wrap="nowrap" gap="xs">
        <Text size="sm" fw={700}>{t(`hostPolicy.short.${permission}`)}</Text>
        <Badge size="sm" color={STATE_COLOR[state]} variant={state === "unknown" || state === "unavailable" ? "outline" : "light"} style={{ flexShrink: 0 }}>
          {t(`hostPolicy.state.${state}`)}
        </Badge>
      </Group>
      <Text size="sm">{t(`hostPolicy.about.${permission}`)}</Text>
      {state === "unknown" && <Text size="xs" c="dimmed">{t("hostPolicy.unknownHint")}</Text>}
      {reason && <Text size="xs" c="dimmed">{t(`hostPolicy.unavailable.${reason}`)}</Text>}
      {state === "off" && (
        <>
          <Text size="xs" c="dimmed">
            {command.file ? t("hostPolicy.enableLite") : t(host.osFamily === "Windows" ? "hostPolicy.enableWindows" : "hostPolicy.enable")}
            {command.file && <> <Code fz="xs">{command.file}</Code></>}
          </Text>
          <Group gap={4} wrap="nowrap" align="flex-start">
            <Code block fz="xs" style={{ flex: 1, minWidth: 0, whiteSpace: "pre-wrap", overflowWrap: "anywhere" }}>{command.code}</Code>
            <CopyButton value={command.code} timeout={2000}>
              {({ copied, copy }) => (
                <Tooltip label={copied ? t("common.copied") : t("common.copy")}>
                  <ActionIcon color={copied ? "teal" : "gray"} onClick={copy} aria-label={copied ? t("common.copied") : t("common.copy")}>
                    {copied ? <IconCheck size={16} /> : <IconCopy size={16} />}
                  </ActionIcon>
                </Tooltip>
              )}
            </CopyButton>
          </Group>
        </>
      )}
    </Stack>
  );
}

/**
 * Lokale Rechte eines Hosts als Icon-Reihe: bei jedem Host dieselben Icons in derselben Reihenfolge. Nur Anzeige und
 * Anleitung, nie ein Schalter: Ändern lässt sich die Policy nur auf dem Host.
 *
 * Der Hinweis kommt beim Darüberfahren und beim Durchgehen mit der Tastatur (Pfeiltasten; die Reihe ist ein einziger
 * Tab-Schritt). Klick, Antippen oder Enter halten ihn offen, dann lässt sich der Befehl kopieren. Es gibt je Host nur
 * einen Popover an der ganzen Reihe, sonst wären es in langen Listen Hunderte.
 */
export function PermissionIcons({ host }: { host: PermissionHost }) {
  const { t } = useTranslation();
  const [current, setCurrent] = useState<PermissionKey>(PERMISSIONS[0].key); // zuletzt gezeigtes Icon, Ziel von Tab
  const [mode, setMode] = useState<"closed" | "preview" | "pinned">("closed");
  const buttons = useRef(new Map<PermissionKey, HTMLButtonElement>());
  const timer = useRef<number | undefined>(undefined);
  const returningFocus = useRef(false);

  const later = (run: () => void, ms: number) => {
    window.clearTimeout(timer.current);
    timer.current = window.setTimeout(run, ms);
  };
  useEffect(() => () => window.clearTimeout(timer.current), []);

  const show = (key: PermissionKey, next: "preview" | "pinned") => {
    window.clearTimeout(timer.current);
    setCurrent(key);
    setMode(next);
  };

  const close = useCallback(() => {
    window.clearTimeout(timer.current);
    setMode("closed");
    if (mode !== "pinned") return;
    // Fokus zurück aufs Icon, ohne dass der Hinweis dadurch gleich wieder aufgeht
    returningFocus.current = true;
    window.setTimeout(() => {
      buttons.current.get(current)?.focus({ preventScroll: true });
      returningFocus.current = false;
    });
  }, [mode, current]);

  useEffect(() => {
    if (mode === "closed") return;
    const onKey = (e: globalThis.KeyboardEvent) => {
      if (e.key === "Escape") close();
    };
    window.addEventListener("keydown", onKey);
    return () => window.removeEventListener("keydown", onKey);
  }, [mode, close]);

  // Nur mit der Maus: Am Touchscreen gibt es kein Darüberfahren, dort öffnet das Antippen (onClick).
  const enter = (e: PointerEvent, key: PermissionKey) => {
    if (e.pointerType === "touch" || mode === "pinned") return;
    if (mode === "preview") show(key, "preview");
    else later(() => show(key, "preview"), 150);
  };
  const leave = (e: PointerEvent) => {
    if (e.pointerType !== "touch" && mode !== "pinned") later(() => setMode("closed"), 200);
  };

  const onKeyDown = (e: KeyboardEvent, index: number) => {
    const last = PERMISSIONS.length - 1;
    const next = e.key === "ArrowRight" ? (index === last ? 0 : index + 1)
      : e.key === "ArrowLeft" ? (index === 0 ? last : index - 1)
        : e.key === "Home" ? 0
          : e.key === "End" ? last
            : null;
    if (next === null) return;
    e.preventDefault();
    buttons.current.get(PERMISSIONS[next].key)?.focus();
  };

  const pinned = mode === "pinned";
  return (
    // Klicks bleiben hier (auch die aus dem Popover): Sonst öffnet die Zeile darunter den Host.
    <Box component="span" className="perm-wrap" onClick={(e) => e.stopPropagation()}>
      <Popover opened={mode !== "closed"} width={340} position="bottom-start" offset={6} shadow="md" withRoles={false} trapFocus={pinned}
        closeOnClickOutside={false} closeOnEscape={false} withOverlay={pinned} overlayProps={{ backgroundOpacity: 0, onClick: close }}>
        <Popover.Target>
          <span role="toolbar" aria-label={t("hostPolicy.rowLabel", { name: host.name })} className="perm-row" onPointerLeave={leave}>
            {PERMISSIONS.map(({ key }, index) => {
              const { state } = permissionState(key, host);
              return (
                <UnstyledButton
                  key={key}
                  ref={(node: HTMLButtonElement | null) => {
                    if (node) buttons.current.set(key, node);
                    else buttons.current.delete(key);
                  }}
                  className="perm-button"
                  data-active={(mode !== "closed" && current === key) || undefined}
                  tabIndex={current === key ? 0 : -1}
                  aria-label={`${t(`hostPolicy.short.${key}`)}: ${t(`hostPolicy.state.${state}`)}`}
                  aria-haspopup="dialog"
                  aria-expanded={pinned && current === key}
                  onPointerEnter={(e) => enter(e, key)}
                  onFocus={(e) => {
                    if (!returningFocus.current && !pinned && e.currentTarget.matches(":focus-visible")) show(key, "preview");
                  }}
                  onBlur={() => {
                    if (!pinned) later(() => setMode("closed"), 0);
                  }}
                  onKeyDown={(e) => onKeyDown(e, index)}
                  onClick={() => show(key, "pinned")}
                >
                  <PermissionIcon permission={key} state={state} />
                </UnstyledButton>
              );
            })}
          </span>
        </Popover.Target>
        <Popover.Dropdown p="sm" maw="calc(100vw - 2rem)" role="dialog" tabIndex={-1} aria-label={t(`hostPolicy.short.${current}`)}
          onPointerEnter={() => !pinned && window.clearTimeout(timer.current)} onPointerLeave={leave}>
          <PermissionDetails permission={current} host={host} />
        </Popover.Dropdown>
      </Popover>
    </Box>
  );
}
