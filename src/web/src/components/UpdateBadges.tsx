import type { ReactNode } from "react";
import { Link } from "react-router";
import { Badge, Text, Tooltip } from "@mantine/core";
import { useTranslation } from "react-i18next";
import { openKev, type UpdateCounts } from "../api";

type Size = "xs" | "sm";

/** Badge, das zum passenden Reiter des Hosts führt (die Zeile darunter ist oft selbst klickbar); ohne hostId nur Anzeige. */
function TabBadge({ hostId, tab, color, size, children }: { hostId?: string; tab: string; color: string; size: Size; children: ReactNode }) {
  return hostId
    ? (
      <Badge component={Link} to={`/hosts/${hostId}?tab=${tab}`} onClick={(e) => e.stopPropagation()} color={color} size={size} style={{ cursor: "pointer" }}>
        {children}
      </Badge>
    )
    : <Badge color={color} size={size}>{children}</Badge>;
}

/**
 * Aktiv ausgenutzte Lücke. Rot drängt nur, wogegen es etwas gibt; ohne Fix orange, laut Distribution nicht relevant grau.
 * Ohne count steht keine Zahl dabei (ein Stack, in dessen Containern dieselbe Lücke mehrfach stecken kann).
 */
export function KevBadge({ state = "Fixable", count, size = "sm" }: { state?: "Fixable" | "NoFix" | "NotRelevant"; count?: number; size?: Size }) {
  const { t } = useTranslation();
  return state === "Fixable"
    ? <Tooltip label={t("security.kevHint")}><Badge size={size} color="red" variant="filled">KEV</Badge></Tooltip>
    : (
      <Tooltip label={t(`updateState.kevHint.${state}`)} multiline w={300}>
        <Badge size={size} color={state === "NoFix" ? "orange" : "gray"}>{count === undefined ? t(`updateState.kevPlain.${state}`) : t(`updateState.kev.${state}`, { count })}</Badge>
      </Tooltip>
    );
}

/** Was neben der roten KEV-Zahl steht: wie viele noch keinen Fix haben und wie viele nicht relevant sind; null = nichts davon. */
export function KevAside({ kev, hosts }: { kev: Pick<UpdateCounts, "kevNoFix" | "kevNotRelevant">; hosts?: number }) {
  const { t } = useTranslation();
  const [noFix, notRelevant] = [kev.kevNoFix ?? 0, kev.kevNotRelevant ?? 0];
  return (
    <>
      {!!hosts && <span style={{ display: "block" }}>{t("overview.onHosts", { count: hosts })}</span>}
      {noFix > 0 && <Text span size="xs" c="orange" fw={600} display="block">{t("updateState.kevNoFix", { count: noFix })}</Text>}
      {notRelevant > 0 && <span style={{ display: "block" }}>{t("updateState.kevNotRelevant", { count: notRelevant })}</span>}
    </>
  );
}

export function ContainerUpdatesBadge({ hostId, count, size = "sm" }: { hostId?: string; count: number; size?: Size }) {
  const { t } = useTranslation();
  return <TabBadge hostId={hostId} tab="containers" color="blue" size={size}>{t("security.containerBadge", { count })}</TabBadge>;
}

export function ProgramUpdatesBadge({ hostId, count, size = "sm" }: { hostId?: string; count: number; size?: Size }) {
  const { t } = useTranslation();
  return <TabBadge hostId={hostId} tab="software" color="blue" size={size}>{t("updateState.programs", { count })}</TabBadge>;
}

/** Von einer Regel zurückgehalten: Kein Patch-Job installiert sie, deshalb stehen sie neben den offenen und nicht darin. */
export function HeldBadge({ count, security = 0, size = "sm" }: { count: number; security?: number; size?: Size }) {
  const { t } = useTranslation();
  return (
    <Tooltip label={`${t("updateState.heldHint")}${security > 0 ? ` ${t("updateState.heldSecurity", { count: security })}` : ""}`} multiline w={280}>
      <Badge size={size} color="gray">{t("updateState.held", { count })}</Badge>
    </Tooltip>
  );
}

/**
 * Update-Stand eines Hosts als Badges: überall dieselbe Auswahl, Reihenfolge und Farbe. Die Zahlen rechnet allein der Server
 * (HostUpdates); hier wird nichts gezählt. Gehört in eine Group mit gap="xs".
 */
export function UpdateBadges({ host: h, hostId, size = "sm" }: { host: UpdateCounts; hostId?: string; size?: Size }) {
  const { t } = useTranslation();
  const containers = h.containerUpdates ?? 0;
  const programs = h.programUpdates ?? 0;
  const held = h.heldUpdates ?? 0;
  const [noFix, notRelevant] = [h.kevNoFix ?? 0, h.kevNotRelevant ?? 0];
  return (
    <>
      {openKev(h) > 0 && <KevBadge size={size} />}
      {noFix > 0 && <KevBadge state="NoFix" count={noFix} size={size} />}
      {!h.lastScanAt ? (
        <Badge size={size} color="gray">{t("updateState.notScanned")}</Badge>
      ) : h.pendingUpdates > 0 ? (
        <TabBadge hostId={hostId} tab="updates" color={h.securityUpdates > 0 ? "pink" : "gray"} size={size}>
          {t("updateState.system", { count: h.pendingUpdates })}{h.securityUpdates > 0 && ` · ${h.securityUpdates} Sec`}
        </TabBadge>
      ) : containers + programs === 0 && openKev(h) + noFix === 0 && <Badge size={size} color="teal">{t("overview.upToDate")}</Badge>}
      {containers > 0 && <ContainerUpdatesBadge hostId={hostId} count={containers} size={size} />}
      {programs > 0 && <ProgramUpdatesBadge hostId={hostId} count={programs} size={size} />}
      {held > 0 && <HeldBadge count={held} security={h.heldSecurityUpdates} size={size} />}
      {notRelevant > 0 && <KevBadge state="NotRelevant" count={notRelevant} size={size} />}
    </>
  );
}
