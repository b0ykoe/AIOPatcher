import { useEffect, useState } from "react";
import { Link } from "react-router";
import { Alert, Anchor, Badge, Group, Loader, Modal, Stack, Switch, Table, Text, Tooltip, UnstyledButton } from "@mantine/core";
import { IconAlertTriangle } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, formatDateTime, formatRelative, type ContainerItem, type ContainerVulnList } from "../api";
import { blockerOf, crashed, isRunning, isUpdate, lastRan } from "../containers";
import { errorText } from "./ui";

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

/** CVEs: aktiv ausgenutzte zuerst, dann nach Anzahl; was nicht läuft, ist nicht angreifbar und kommt danach. */
export const cveRank = (c: ContainerItem) => (c.vulns?.state !== "ok" ? 1 : -(c.vulns.kev * 1000 + c.vulns.count) * (isRunning(c) ? 1000 : 1));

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
 * CVE-Spalte: Anzahl relevanter Lücken im Image (KEV rot), sonst warum es (noch) keine Angabe gibt. Läuft der Container nicht,
 * ist die Lücke gerade nicht angreifbar: gleiche Angabe, aber grau.
 */
export function VulnCell({ c, onOpen }: { c: ContainerItem; onOpen: () => void }) {
  const { t } = useTranslation();
  const v = c.vulns;
  if (!v || v.state === "off") return null;
  if (v.state === "ok") {
    return v.count === 0 ? (
      <Tooltip label={t("containers.cvesNoneHint", { count: v.packages, os: v.os ?? "", when: formatRelative(v.scannedAt) })} multiline w={300}>
        <Badge size="sm" variant="light" color="teal">{t("containers.cvesNone")}</Badge>
      </Tooltip>
    ) : (
      <UnstyledButton onClick={onOpen} aria-label={t("containers.vulnTitle", { name: c.name })}>
        <Tooltip label={t("containers.cvesIdleHint")} disabled={isRunning(c)} multiline w={300}>
          <Badge size="sm" color={!isRunning(c) ? "gray" : v.kev > 0 ? "red" : "orange"} style={{ cursor: "pointer" }}>
            {t("security.cveCount", { count: v.count })}{v.kev > 0 ? " · KEV" : ""}
          </Badge>
        </Tooltip>
      </UnstyledButton>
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

/** Relevante Lücken im Image eines Containers. */
export function ContainerVulnModal({ hostId, name, onClose }: { hostId: string; name: string | null; onClose: () => void }) {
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
                    <Table.Tr key={`${v.cve}-${v.package}`}>
                      <Table.Td>
                        <Group gap={6} wrap="nowrap">
                          <Anchor component={Link} to={`/cves/${v.cve}`} size="sm" ff="monospace">{v.cve}</Anchor>
                          {v.isKev && (
                            <Tooltip label={v.kevName ?? "KEV"} disabled={!v.kevName}>
                              <Badge size="xs" color="red">KEV</Badge>
                            </Tooltip>
                          )}
                          {v.unimportant && (
                            <Tooltip label={t("containers.unimportantHint")} multiline w={320}>
                              <Badge size="xs" color="gray" variant="outline">{t("security.unimportant")}</Badge>
                            </Tooltip>
                          )}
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
          <Text size="xs" c="dimmed">{t("containers.vulnFix")}</Text>
          {data.scannedAt && <Text size="xs" c="dimmed">{t("containers.scanned", { when: formatRelative(data.scannedAt) })}</Text>}
        </Stack>
      )}
    </Modal>
  );
}
