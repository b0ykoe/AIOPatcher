import { useEffect, useState } from "react";
import { Link } from "react-router";
import { Alert, Anchor, Badge, Group, Loader, Modal, Stack, Switch, Table, Text, Tooltip, UnstyledButton } from "@mantine/core";
import { IconAlertTriangle, IconEyeOff } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type ContainerItem, type ContainerVulnList, type ContainerVulns } from "../api";
import { blockerOf, crashed, isRunning, isUpdate, lastRan } from "../containers";
import { t as tGlobal } from "../i18n";
import { errorText } from "./ui";
import { KevBadge } from "./UpdateBadges";
import { StateBadge, urgencyColor } from "./VulnActions";

// Zellen der Container-Listen (Containers-Reiter und Inventar → Stacks): Status, Registry und Lücken eines Containers.

/** Registry-Spalte: neues Image zuerst (App mit Update-Skript: neue Version), dann Probleme, dann der Rest. */
export const registryRank = (c: ContainerItem) => (isUpdate(c) || c.recipe?.available ? 0 : c.pinned || (c.localImage && !c.baseImage) ? 4 : c.checkError ? 1 : c.checkedAt ? 3 : 2);

/** Status: Auffälliges zuerst (abgestürzt, ungesund, startet neu), dann laufende, zuletzt gestoppte. */
export const stateRank = (c: ContainerItem) => {
  const state = (c.state ?? "").toLowerCase();
  if (crashed(c)) return 0;
  if (state === "running" && c.health === "unhealthy") return 1;
  if (state === "restarting") return 2;
  if (state === "running") return 3;
  if (state === "paused") return 4;
  return 5;
};

/** CVEs: aktiv ausgenutzte zuerst (mit Fix vor ohne), dann nach Anzahl; was nicht läuft, ist nicht angreifbar und kommt danach. */
export const cveRank = (c: ContainerItem) => (c.vulns?.state !== "ok" ? 1 : -(c.vulns.kev * 1e6 + (c.vulns.kevNoFix ?? 0) * 1e3 + c.vulns.count) * (isRunning(c) ? 1e9 : 1));

/**
 * Farbe und KEV-Zusatz zur Anzahl der Lücken, für einen Container oder einen ganzen Stack: rot nur, wo ein neueres Image bereitliegt, sonst
 * orange. Läuft keiner, ist gerade nichts angreifbar: grau. Laufen einige, zählen nur sie.
 */
export function vulnTone(items: ContainerItem[]): { color: string; kev: string } {
  const running = items.filter(isRunning);
  const counted = running.length > 0 ? running : items;
  const [fixable, noFix] = [counted.some((c) => (c.vulns?.kev ?? 0) > 0), counted.some((c) => (c.vulns?.kevNoFix ?? 0) > 0)];
  return {
    color: running.length === 0 ? "gray" : fixable ? "red" : "orange",
    kev: fixable ? " · KEV" : noFix ? ` · ${tGlobal("updateState.kevPlain.NoFix")}` : "",
  };
}

/** Was im Image steckt, aber nicht zählt, mit Grund; "" = nichts. */
const vulnAside = (v: ContainerVulns) => {
  const parts = [
    v.accepted ? tGlobal("containers.cvesAccepted", { count: v.accepted }) : null,
    v.notRelevant ? tGlobal("containers.cvesNotRelevant", { count: v.notRelevant }) : null,
  ].filter((x) => x !== null);
  return parts.length > 0 ? tGlobal("containers.cvesAside", { list: parts.join(", ") }) : "";
};

const stateLabel = {
  running: "containers.state_running",
  exited: "containers.state_exited",
  dead: "containers.state_dead",
  restarting: "containers.state_restarting",
  paused: "containers.state_paused",
  created: "containers.state_created",
  removing: "containers.state_removing",
} as const;

/** Status mit Farbe: läuft (grün), ungesund (orange), abgestürzt (rot), sonst beendet (grau); darunter seit wann bzw. letzter Lauf und Exit-Code. */
export function StateCell({ c }: { c: ContainerItem }) {
  const { t } = useTranslation();
  const state = (c.state ?? "").toLowerCase();
  const stopped = state === "exited" || state === "dead";
  const color = state === "running" ? (c.health === "unhealthy" ? "orange" : "teal")
    : stopped ? (crashed(c) ? "red" : "gray")
    : state === "restarting" ? "yellow" : "gray";
  const label = state === "running" && c.health === "unhealthy" ? t("containers.unhealthy")
    : state in stateLabel ? t(stateLabel[state as keyof typeof stateLabel]) : (c.state ?? "–");
  const ended = lastRan(c);
  const details = [
    state === "running" && c.startedAt ? t("containers.since", { when: formatRelative(c.startedAt) }) : null,
    ended ? t("containers.lastRan", { when: formatRelative(ended) }) : null,
    stopped && c.exitCode != null ? t("containers.exitCode", { code: c.exitCode }) : null,
  ].filter((x) => x !== null);
  const hint = [c.restartPolicy ? t("containers.restartPolicy", { policy: c.restartPolicy }) : null, ended ? t("containers.lastRan", { when: formatDateTime(ended) }) : null]
    .filter(Boolean).join("\n");
  return (
    <Stack gap={2} align="flex-start">
      <Tooltip label={hint} disabled={!hint} style={{ whiteSpace: "pre" }}>
        <Badge size="sm" variant="light" color={color}>{label}</Badge>
      </Tooltip>
      {details.length > 0 && <Text size="xs" c="dimmed">{details.join(" · ")}</Text>}
    </Stack>
  );
}

export function RegistryCell({ c }: { c: ContainerItem }) {
  const { t } = useTranslation();
  // App mit eigenem Update-Skript: Das Skript aktualisiert alle zusammen, der Stand steht im Kopf des Stacks
  if (c.recipe) {
    return (
      <Tooltip label={t("containers.recipeRowHint", { app: c.recipe.app, name: c.recipe.name })} multiline w={300}>
        <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{t("containers.recipeRow", { name: c.recipe.name })}</Text>
      </Tooltip>
    );
  }
  if (c.localImage && !c.baseImage) {
    return (
      <Tooltip label={t("containers.localBuildHint")} multiline w={300}>
        <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{t("containers.localBuild")}</Text>
      </Tooltip>
    );
  }
  if (c.pinned || c.updateBlocker === "pinned") return <Text size="xs" c="dimmed">{t("security.pinned")}</Text>;
  if (c.checkError) {
    return (
      <Tooltip label={c.checkError} multiline w={300}>
        <Text size="xs" c="dimmed">{t("security.checkFailed")}</Text>
      </Tooltip>
    );
  }
  const base = c.baseImage ? t("containers.baseHint", { image: c.baseImage }) : null;
  if (isUpdate(c)) {
    return (
      <Tooltip label={base} disabled={!base} multiline w={300}>
        <Badge size="sm" color="blue">{c.baseImage ? t("containers.baseNew") : t("security.newImage")}</Badge>
      </Tooltip>
    );
  }
  // Neues Image da, aber nicht von hier aus: kein Update, das jemand hier erledigen könnte (grau; der Grund steht daneben)
  if (c.newImage && blockerOf(c)) return <Badge size="sm" color="gray">{t("security.newImage")}</Badge>;
  if (c.checkedAt) {
    return (
      <Tooltip label={[base, t("security.checked", { when: formatRelative(c.checkedAt) })].filter(Boolean).join(" ")} multiline w={300}>
        <Badge size="sm" color="teal">{t("security.upToDate")}</Badge>
      </Tooltip>
    );
  }
  return <Text size="xs" c="dimmed">…</Text>;
}

/**
 * CVE-Spalte: Anzahl offener Lücken im Image, sonst warum es (noch) keine Angabe gibt. Läuft der Container nicht, ist die Lücke gerade
 * nicht angreifbar: gleiche Angabe, aber grau. Was nicht zählt, steht im Tooltip, aktiv ausgenutztes immer sichtbar daneben.
 */
export function VulnCell({ c, onOpen }: { c: ContainerItem; onOpen: () => void }) {
  const { t } = useTranslation();
  const v = c.vulns;
  if (!v || v.state === "off") return null;
  if (v.state === "ok") {
    const [tone, aside] = [vulnTone([c]), vulnAside(v)];
    const hint = [
      v.count === 0 ? t("containers.cvesNoneHint", { count: v.packages, os: v.os ?? "", when: formatRelative(v.scannedAt) }) : isRunning(c) ? "" : t("containers.cvesIdleHint"),
      aside,
    ].filter(Boolean).join(" ");
    const badge = (
      <Tooltip label={hint} disabled={!hint} multiline w={300}>
        {v.count === 0
          ? <Badge size="sm" variant="light" color="teal" style={aside ? { cursor: "pointer" } : undefined}>{t("containers.cvesNone")}</Badge>
          : <Badge size="sm" color={tone.color} style={{ cursor: "pointer" }}>{t("security.cveCount", { count: v.count })}{tone.kev}</Badge>}
      </Tooltip>
    );
    return (
      <Group gap={4} wrap="wrap">
        {v.count === 0 && !aside ? badge : <UnstyledButton display="flex" onClick={onOpen} aria-label={t("containers.vulnTitle", { name: c.name })}>{badge}</UnstyledButton>}
        {!!v.kevNotRelevant && <KevBadge state="NotRelevant" count={v.kevNotRelevant} />}
      </Group>
    );
  }
  const [label, hint] = v.state === "pending" ? ["…", t("containers.cvesPending")]
    : v.state === "agent" ? [t("containers.cvesAgent"), t("containers.cvesAgentHint")]
    : [t("containers.cvesUnsupported"), v.error ?? ""];
  return (
    <Tooltip label={hint} multiline w={300}>
      <Text size="xs" c="dimmed" style={{ cursor: "help" }}>{label}</Text>
    </Tooltip>
  );
}

/** Lücken im Image eines Containers: offene zuerst, akzeptierte am Ende. idle = er läuft nicht, dann drängt nichts rot. */
export function ContainerVulnModal({ hostId, name, idle, onClose }: { hostId: string; name: string | null; idle: boolean; onClose: () => void }) {
  const { t, i18n } = useTranslation();
  const [data, setData] = useState<ContainerVulnList | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [showUnimportant, setShowUnimportant] = useState(false);

  useEffect(() => {
    if (!name) return;
    setData(null);
    setError(null);
    api.get<ContainerVulnList>(`/api/hosts/${hostId}/containers/${encodeURIComponent(name)}/vulnerabilities`).then(setData).catch((e) => setError(errorText(e)));
  }, [hostId, name]);

  const percent = (n: number | null) => (n == null ? "–" : `${(n * 100).toLocaleString(i18n.language, { maximumFractionDigits: 1 })} %`);
  // Aktiv ausgenutztes bleibt immer sichtbar, auch wenn Debian es fuer unwichtig haelt.
  const boring = (v: { unimportant: boolean; isKev: boolean }) => v.unimportant && !v.isKev;
  const hidden = (data?.items ?? []).filter(boring).length;
  const shown = (data?.items ?? []).filter((v) => showUnimportant || !boring(v));
  const open = (data?.items ?? []).filter((v) => !v.acknowledged && !v.unimportant);
  const kevColor = (v: ContainerVulnList["items"][number]) => (idle ? "gray" : urgencyColor([v]));

  return (
    <Modal opened={name !== null} onClose={onClose} size="xl" title={<Text fw={700}>{t("containers.vulnTitle", { name: name ?? "" })}</Text>}>
      {error && <Alert color="red" icon={<IconAlertTriangle size={18} />}>{error}</Alert>}
      {!error && !data && <Loader size="sm" />}
      {data && (
        <Stack gap="sm">
          <Text size="sm" c="dimmed">{t("containers.vulnIntro", { image: data.image, os: data.os ?? "–", count: data.packages })}</Text>
          {/* Was Debian als unwichtig führt, steht hinter einem Schalter – außer es wird aktiv ausgenutzt (KEV). */}
          {hidden > 0 && (
            <Switch size="xs" checked={showUnimportant} onChange={(e) => setShowUnimportant(e.currentTarget.checked)}
              label={t("containers.showUnimportant", { count: hidden })} description={t("containers.unimportantHint")} />
          )}
          {shown.length === 0 ? <Text size="sm">{t(hidden > 0 ? "containers.vulnOnlyUnimportant" : "containers.vulnEmpty")}</Text> : (
            <Table.ScrollContainer minWidth={560}>
              <Table>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t("containers.colCve")}</Table.Th>
                    <Table.Th>{t("containers.colPackage")}</Table.Th>
                    <Table.Th>{t("containers.colVersion")}</Table.Th>
                    <Table.Th ta="right">EPSS</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {shown.map((v) => (
                    <Table.Tr key={`${v.cve}-${v.package}`} style={v.acknowledged ? { opacity: 0.55 } : undefined}>
                      <Table.Td>
                        <Group gap={6} wrap="wrap">
                          <Anchor component={Link} to={`/cves/${v.cve}`} size="sm" ff="monospace">{v.cve}</Anchor>
                          {v.isKev && (
                            <Tooltip label={v.kevName ?? "KEV"} disabled={!v.kevName}>
                              <Badge size="sm" color={kevColor(v)} variant={kevColor(v) === "red" ? "filled" : undefined}>KEV</Badge>
                            </Tooltip>
                          )}
                          {v.unimportant && <StateBadge state="NotRelevant" hint={t("containers.unimportantHint")} />}
                          {v.acknowledged && <Badge size="sm" color="gray" variant="outline" leftSection={<IconEyeOff size={10} />}>{t("vulns.acknowledged")}</Badge>}
                        </Group>
                      </Table.Td>
                      <Table.Td>
                        <Text size="sm">{v.installed ?? v.package}</Text>
                        {/* OSV kennt nur Quellpakete: "apache2" ist hier apache2-utils */}
                        {v.installed && <Text size="xs" c="dimmed">{t("containers.colSource", { name: v.package })}</Text>}
                      </Table.Td>
                      <Table.Td><Text size="xs" ff="monospace" c="dimmed">{v.installedVersion ?? "–"}</Text></Table.Td>
                      <Table.Td ta="right" style={{ fontVariantNumeric: "tabular-nums" }}>{percent(v.epss)}</Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
          {open.length > 0 && <Text size="xs" c="dimmed">{t(open.every((v) => v.state === "NoFix") ? "containers.vulnNoFix" : "containers.vulnFix")}</Text>}
          {data.scannedAt && <Text size="xs" c="dimmed">{t("containers.scanned", { when: formatRelative(data.scannedAt) })}</Text>}
        </Stack>
      )}
    </Modal>
  );
}
