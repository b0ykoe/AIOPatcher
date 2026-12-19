import { useCallback, useEffect, useState, type ReactNode } from "react";
import { Alert, Anchor, Badge, Box, Button, Card, Code, Group, Loader, Modal, Select, Stack, Table, Text, Tooltip } from "@mantine/core";
import { IconBrandDocker, IconCloudDownload, IconHistory, IconRefresh, IconServer, IconShieldLock, IconStack2 } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { Link } from "react-router";
import { useCan } from "../App";
import { api, describeRequester, formatDateTime, formatRelative, isActiveJob, type PortainerServer, type PortainerStack, type StackJob, type StacksOverview } from "../api";
import { FeatureOffHint } from "../features";
import { useSiteScope } from "../siteScope";
import { useUrlText, useUrlValue } from "../urlState";
import { CardTitle, EmptyState, errorText, JobStatusBadge, notifyError } from "../components/ui";
import { confirmStackUpdate } from "../components/stackUpdate";
import { ContainerTable, countFilters, StackFilterBar, StackSummary } from "../components/ContainerTable";
import { blockerShort, isRunning, matchesFilter, rowMatches, stackFilters, stackRows, type StackFilter } from "../containers";

const stateColor = { outdated: "blue", current: "teal", unknown: "gray" } as const;

const ALL = "all";

/** Portainer-Stacks in denselben Filtern wie die der Docker-Hosts; aufzuräumen gibt es dort nichts. */
const portainerMatches = (s: PortainerStack, filter: StackFilter, query: string) =>
  (filter === "all" || (filter === "outdated" ? s.updateAvailable : filter === "active" ? s.containers.some(isRunning) : filter === "stopped" && !s.containers.some(isRunning)))
  && (query === "" || [s.name, s.environmentName, ...s.containers.flatMap((c) => [c.name, c.image])].some((x) => x?.toLowerCase().includes(query)));

/** Kachel eines Servers (wie die Umgebungen in Portainer): was dort liegt und was zu tun ist; ein Klick zeigt nur ihn. */
function ServerTile({ icon, name, detail, selected, onSelect, guarded, children }: {
  icon: ReactNode; name: string; detail: string; selected: boolean; onSelect: () => void; guarded?: boolean; children?: ReactNode;
}) {
  const { t } = useTranslation();
  return (
    <Card component="button" type="button" padding="sm" aria-pressed={selected} onClick={onSelect}
      style={{ cursor: "pointer", textAlign: "left", color: "inherit", font: "inherit", borderColor: selected ? "var(--mantine-color-violet-5)" : undefined }}>
      <Group gap={6} wrap="nowrap">
        {icon}
        <Text fw={700} size="sm" truncate>{name}</Text>
        {guarded && <IconShieldLock size={14} style={{ flexShrink: 0 }} aria-label={t("manager.protectedHost")} />}
      </Group>
      <Text size="xs" c="dimmed" mt={2} truncate>{detail}</Text>
      {children && <Group gap={6} mt="xs" wrap="wrap">{children}</Group>}
    </Card>
  );
}

/**
 * Inventar → Stacks, ein Portainer in klein: oben die Server als Kacheln, darunter Suche und Filter, dann je Server eine kompakte
 * Liste seiner Stacks (dieselbe wie im Containers-Reiter) bzw. die Stacks aus Portainer. Leerzustand nur, wenn es weder
 * Docker-Hosts noch Portainer gibt.
 */
export function StacksPage() {
  const { t } = useTranslation();
  const can = useCan();
  const { scoped, fresh } = useSiteScope();
  const [data, setData] = useState<StacksOverview | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState<string | null>(null);
  const [filter, setFilter] = useUrlValue<StackFilter>("show", "all", stackFilters);
  const [server, setServer] = useUrlValue<string>("server", ALL);
  const [search, setSearch] = useUrlText("q");
  /** Auswahl der Kästchen: immer nur auf einem Server, jeder Job läuft auf einem */
  const [selection, setSelection] = useState<{ host: string; keys: ReadonlySet<string> }>({ host: "", keys: new Set() });
  const [log, setLog] = useState<StackJob | null>(null);

  const load = useCallback(() => {
    api.get<StacksOverview>(scoped("/api/stacks"))
      .then(fresh((overview: StacksOverview) => {
        setData(overview);
        setError(null);
      }))
      .catch(fresh((e: unknown) => setError(errorText(e))));
  }, [scoped, fresh]);

  // Läuft ein Update, öfter nachsehen
  const running = data?.servers.some((s) => s.jobs.some((j) => isActiveJob(j.status))) ?? false;
  useEffect(() => {
    load();
    const timer = setInterval(load, running ? 5000 : 60000);
    return () => clearInterval(timer);
  }, [load, running]);

  const hosts = data?.hosts ?? [];
  const refresh = async (server: PortainerServer) => {
    setBusy(server.id);
    try {
      await api.post(`/api/integrations/${server.id}/portainer/refresh`);
    } catch (e) {
      notifyError(e);
    } finally {
      setBusy(null);
      load();
    }
  };

  const update = (server: PortainerServer, stack: PortainerStack) =>
    confirmStackUpdate({
      integrationId: server.id, stackId: stack.id, name: stack.name, git: stack.git, gitRef: stack.gitRef, count: stack.containers.length,
      stopped: stack.containers.filter((c) => !isRunning(c)).map((c) => c.name),
    }, load);

  if (error) return <Alert color="red">{error}</Alert>;
  if (!data) return <Loader size="sm" />;
  if (data.servers.length === 0 && hosts.length === 0) {
    return (
      <Card>
        <EmptyState icon={<IconBrandDocker size={28} />} title={t("stacks.emptyTitle")} text={t("stacks.emptyText")}
          action={can.admin ? <Button variant="light" component={Link} to="/settings/integrations">{t("stacks.addPortainer")}</Button> : undefined} />
      </Card>
    );
  }

  // --- Server, Suche, Filter: Zahlen und Listen aus denselben Zeilen ---------------------------------
  const docker = hosts.map((host) => ({ host, rows: stackRows(host.containers, host.containerManagement?.protection) }));
  const tiles = docker.length + data.servers.length;
  // Ein Link auf einen Server, den es nicht mehr gibt, zeigt alle
  const active = [...hosts, ...data.servers].some((s) => s.id === server) ? server : ALL;
  const on = (id: string) => active === ALL || active === id;
  const query = search.trim().toLowerCase();
  const shownHosts = docker.filter((d) => on(d.host.id));
  const shownServers = data.servers.filter((s) => on(s.id));
  const count = Object.fromEntries(stackFilters.map((f) => [f, countFilters(shownHosts.flatMap((d) => d.rows).filter((r) => rowMatches(r, query)))[f]
    + shownServers.flatMap((s) => s.stacks).filter((s) => portainerMatches(s, f, query)).length])) as Record<StackFilter, number>;
  const size = (stacks: number, containers: number) => `${t("containers.stackCount", { count: stacks })} · ${t("containers.stackContainers", { count: containers })}`;
  const live = (rows: ReturnType<typeof stackRows>) => rows.filter((r) => r.group !== "cleanup").length;
  const choose = (id: string) => {
    setServer(id);
    setSelection({ host: "", keys: new Set() });
  };
  // Stacks, die Portainer und der Agent melden, in der Summe nur einmal zählen
  const listed = new Set(data.servers.map((s) => s.id));
  const own = hosts.flatMap((h) => h.containers.filter((c) => !c.portainer || !listed.has(c.portainer.integrationId)));
  const ownStacks = docker.reduce((n, d) => n + live(d.rows.filter((r) => !r.items.some((c) => c.portainer && listed.has(c.portainer.integrationId)))), 0);
  const portainerStacks = data.servers.flatMap((s) => s.stacks);
  const outdated = portainerStacks.filter((s) => s.updateAvailable).length;
  const portainerBadge = (n: number) => n > 0 && <Badge size="xs" color="blue">{t("stacks.outdatedCount", { count: n })}</Badge>;
  const visible = (filter === "all" && query === "") || count[filter] > 0;

  return (
    <Stack gap="md">
      {tiles > 1 && (
        <>
          <Box className="server-grid" visibleFrom="sm">
            <ServerTile icon={<IconStack2 size={16} style={{ flexShrink: 0 }} />} name={t("stacks.allServers")} selected={active === ALL} onSelect={() => choose(ALL)}
              detail={size(ownStacks + portainerStacks.length, own.length + portainerStacks.reduce((n, s) => n + s.containers.length, 0))}>
              <StackSummary size="xs" containers={own} />
              {portainerBadge(outdated)}
            </ServerTile>
            {docker.map(({ host, rows }) => (
              <ServerTile key={host.id} icon={<IconServer size={16} style={{ flexShrink: 0 }} />} name={host.name} selected={active === host.id} onSelect={() => choose(host.id)}
                guarded={host.containerManagement?.protection?.host} detail={[host.siteName, size(live(rows), host.containers.length)].filter(Boolean).join(" · ")}>
                <StackSummary size="xs" containers={host.containers} />
              </ServerTile>
            ))}
            {data.servers.map((s) => (
              <ServerTile key={s.id} icon={<IconBrandDocker size={16} style={{ flexShrink: 0 }} />} name={s.name} selected={active === s.id} onSelect={() => choose(s.id)}
                detail={`Portainer · ${size(s.stacks.length, s.stacks.reduce((n, x) => n + x.containers.length, 0))}`}>
                {s.lastError ? <Badge size="xs" color="red">{t("stacks.envDown")}</Badge>
                  : portainerBadge(s.stacks.filter((x) => x.updateAvailable).length) || <Badge size="xs" color="teal">{t("stacks.allCurrent")}</Badge>}
              </ServerTile>
            ))}
          </Box>
          <Select hiddenFrom="sm" aria-label={t("stacks.server")} leftSection={<IconServer size={16} />} allowDeselect={false} value={active} onChange={(v) => v && choose(v)}
            data={[{ value: ALL, label: t("stacks.allServers") }, ...hosts.map((h) => ({ value: h.id, label: h.name })), ...data.servers.map((s) => ({ value: s.id, label: `${s.name} (Portainer)` }))]} />
        </>
      )}

      {!data.updatesEnabled && can.operate && <FeatureOffHint feature="AppUpdates" />}
      {!data.imageChecksEnabled && <FeatureOffHint feature="ContainerChecks" />}

      <StackFilterBar count={count} filter={filter} onFilter={setFilter} query={search} onQuery={setSearch} />
      {!visible && <Card><Text size="sm" c="dimmed">{t(filter === "outdated" && query === "" ? "stacks.noneOutdated" : "stacks.noMatch")}</Text></Card>}

      {/* Docker-Hosts mit Agent: dieselbe Liste wie im Containers-Reiter, je Server mit Überschrift und Link */}
      {shownHosts.filter((d) => d.rows.some((r) => matchesFilter(r, filter) && rowMatches(r, query))).map(({ host: h }) => (
        <ContainerTable key={h.id} containers={h.containers} hostId={h.id} host={{ name: h.name, siteName: h.siteName }} management={h.containerManagement}
          view={{ filter, query }} selection={selection.host === h.id ? selection.keys : undefined} onSelection={(keys) => setSelection({ host: h.id, keys })} onRechecked={load} />
      ))}

      {shownServers.filter((s) => (filter === "all" && query === "") || s.stacks.some((x) => portainerMatches(x, filter, query))).map((server) => {
        const stacks = server.stacks.filter((s) => portainerMatches(s, filter, query));
        const offline = server.environments.filter((e) => e.error || e.status === 2);
        return (
          <Stack key={server.id} gap="md">
            <Card p={0}>
              <CardTitle inset icon={<IconBrandDocker size={18} />}
                badge={server.version ? <Badge size="sm" color="gray">Portainer {server.version}</Badge> : undefined}
                description={[
                  t("stacks.lastCheck", { when: formatRelative(server.lastCheckAt) }),
                  t("stacks.environments", { count: server.environments.length }),
                  server.siteName,
                ].filter(Boolean).join(" · ")}
                actions={can.operate && (
                  <Button size="compact-xs" variant="light" leftSection={<IconRefresh size={14} />} loading={busy === server.id} onClick={() => void refresh(server)}>
                    {t("stacks.refresh")}
                  </Button>
                )}>
                {server.name}
              </CardTitle>

              {(server.lastError || server.freeze || !server.enabled || offline.length > 0) && (
                <Stack gap="xs" px="md" pb="sm">
                  {server.lastError && <Alert color="red" p="xs"><Text size="sm">{server.lastError}</Text></Alert>}
                  {server.freeze && (
                    <Alert color="orange" p="xs">
                      <Text size="sm">{t("stacks.freeze", { name: server.freeze.name, until: formatDateTime(server.freeze.endsAt) })}</Text>
                    </Alert>
                  )}
                  {!server.enabled && <Text size="xs" c="dimmed">{t("stacks.disabled")}</Text>}
                  {offline.map((e) => (
                    <Text key={e.id} size="xs" c="orange">{t("stacks.envProblem", { name: e.name, error: e.error ?? t("stacks.envDown") })}</Text>
                  ))}
                </Stack>
              )}

              {stacks.length === 0 ? (
                <Text size="sm" c="dimmed" px="md" pb="md">{t("stacks.none")}</Text>
              ) : (
                <Table.ScrollContainer minWidth={960}>
                  <Table>
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th>{t("stacks.colStack")}</Table.Th>
                        <Table.Th>{t("stacks.colEnvironment")}</Table.Th>
                        <Table.Th>{t("stacks.colImages")}</Table.Th>
                        <Table.Th>{t("stacks.colState")}</Table.Th>
                        <Table.Th>{t("stacks.colLastUpdate")}</Table.Th>
                        <Table.Th />
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {stacks.map((stack) => (
                        <StackRow key={stack.id} stack={stack} server={server} canUpdate={can.operate && data.updatesEnabled}
                          onUpdate={() => update(server, stack)} onLog={setLog} />
                      ))}
                    </Table.Tbody>
                  </Table>
                </Table.ScrollContainer>
              )}
            </Card>

            {server.jobs.length > 0 && (
              <Card p={0}>
                <CardTitle inset icon={<IconHistory size={18} />}>{t("stacks.historyTitle", { name: server.name })}</CardTitle>
                <Table.ScrollContainer minWidth={760}>
                  <Table>
                    <Table.Thead>
                      <Table.Tr>
                        <Table.Th>{t("stacks.colWhen")}</Table.Th>
                        <Table.Th>{t("stacks.colStack")}</Table.Th>
                        <Table.Th>{t("stacks.colStatus")}</Table.Th>
                        <Table.Th>{t("stacks.colBy")}</Table.Th>
                        <Table.Th>{t("stacks.colResult")}</Table.Th>
                        <Table.Th />
                      </Table.Tr>
                    </Table.Thead>
                    <Table.Tbody>
                      {server.jobs.slice(0, 10).map((job) => (
                        <Table.Tr key={job.id}>
                          <Table.Td>
                            <Tooltip label={formatDateTime(job.createdAt)}>
                              <Text size="sm" style={{ whiteSpace: "nowrap" }}>{formatRelative(job.createdAt)}</Text>
                            </Tooltip>
                          </Table.Td>
                          <Table.Td><Text size="sm" fw={600}>{job.stackName}</Text></Table.Td>
                          <Table.Td><JobStatusBadge status={job.status} size="sm" /></Table.Td>
                          <Table.Td><Text size="sm">{describeRequester(job.requestedBy)}</Text></Table.Td>
                          <Table.Td><Text size="sm" c={job.status === "Failed" ? "red" : "dimmed"} lineClamp={2}>{job.summary ?? "–"}</Text></Table.Td>
                          <Table.Td ta="right">
                            {job.log && <Button size="compact-xs" variant="light" onClick={() => setLog(job)}>{t("stacks.showLog")}</Button>}
                          </Table.Td>
                        </Table.Tr>
                      ))}
                    </Table.Tbody>
                  </Table>
                </Table.ScrollContainer>
              </Card>
            )}
          </Stack>
        );
      })}

      {can.admin && (
        <Text size="xs" c="dimmed">
          {data.servers.length > 0 ? t("stacks.footer") : t("stacks.portainerHint")}{" "}
          <Anchor component={Link} to="/settings/integrations" size="xs">{data.servers.length > 0 ? t("stacks.manage") : t("stacks.addPortainer")}</Anchor>
        </Text>
      )}

      <Modal opened={log !== null} onClose={() => setLog(null)} size="lg" title={<Text fw={800}>{t("stacks.logTitle", { name: log?.stackName ?? "" })}</Text>}>
        {log && (
          <Stack gap="xs">
            <Group gap="xs">
              <JobStatusBadge status={log.status} size="sm" />
              <Text size="xs" c="dimmed">{formatDateTime(log.createdAt)} · {describeRequester(log.requestedBy)}</Text>
            </Group>
            <Code block fz="xs" style={{ whiteSpace: "pre-wrap" }}>{log.log}</Code>
          </Stack>
        )}
      </Modal>
    </Stack>
  );
}

function StackRow({ stack, server, canUpdate, onUpdate, onLog }: {
  stack: PortainerStack; server: PortainerServer; canUpdate: boolean; onUpdate: () => void; onLog: (job: StackJob) => void;
}) {
  const { t } = useTranslation();
  const can = useCan();
  const busy = stack.lastJob !== null && isActiveJob(stack.lastJob.status);
  const shown = stack.containers.slice(0, 4);
  // Angehaltene zählen nicht als Update, von Hand ausrollen (und damit starten) geht aber
  const blocked = (stack.blocker !== null && stack.blocker !== "stackStopped") || server.freeze !== null;
  const why = stack.blocker && t(`stacks.block_${stack.blocker}`);
  const held = stack.updateState === "outdated" && !stack.updateAvailable;
  return (
    <Table.Tr>
      <Table.Td>
        <Group gap={6}>
          <Text size="sm" fw={600} style={{ whiteSpace: "nowrap" }}>{stack.name}</Text>
          {stack.type !== "compose" && <Badge size="sm" color="gray" variant="outline">{stack.type === "swarm" ? "Swarm" : "Kubernetes"}</Badge>}
          {stack.git && (
            <Tooltip label={stack.gitRef ?? ""} disabled={!stack.gitRef}>
              <Badge size="sm" color="gray" variant="outline">Git</Badge>
            </Tooltip>
          )}
          {!stack.active && <Badge size="sm" color="gray">{t("stacks.stopped")}</Badge>}
        </Group>
        {stack.updatedAt && <Text size="xs" c="dimmed">{t("stacks.deployed", { when: formatRelative(stack.updatedAt) })}</Text>}
      </Table.Td>
      <Table.Td><Text size="sm">{stack.environmentName ?? `#${stack.environmentId}`}</Text></Table.Td>
      <Table.Td>
        {stack.containers.length === 0 ? (
          <Text size="xs" c="dimmed">{t("stacks.noContainers")}</Text>
        ) : (
          <Stack gap={2}>
            {shown.map((c) => (
              <Group key={c.name} gap={6} wrap="nowrap">
                <Tooltip label={`${c.name} · ${c.state ?? "?"}`}>
                  <Text size="xs" ff="monospace" lineClamp={1} c={c.state === "running" ? undefined : "dimmed"}>{c.image}</Text>
                </Tooltip>
                {c.imageState === "outdated" && <Badge size="xs" color={held ? "gray" : "blue"}>{t("stacks.newImage")}</Badge>}
                {c.imageState === "local" && <Badge size="xs" color="gray" variant="outline">{t("stacks.local")}</Badge>}
              </Group>
            ))}
            {stack.containers.length > shown.length && <Text size="xs" c="dimmed">+{stack.containers.length - shown.length}</Text>}
          </Stack>
        )}
      </Table.Td>
      <Table.Td>
        <Tooltip label={held && why ? why : t(`stacks.stateHint_${stack.updateState}`)} multiline maw={280}>
          <Badge size="sm" color={held ? "gray" : stateColor[stack.updateState]} style={{ minWidth: "max-content" }}>
            {stack.updateState === "outdated" ? t("stacks.stateOutdated", { count: stack.outdatedImages }) : t(`stacks.state_${stack.updateState}`)}
            {held && stack.blocker && ` · ${blockerShort(stack.blocker)}`}
          </Badge>
        </Tooltip>
      </Table.Td>
      <Table.Td>
        {stack.lastJob ? (
          <Group gap={6} wrap="nowrap" style={{ minWidth: "max-content" }}>
            <JobStatusBadge status={stack.lastJob.status} size="sm" />
            <Anchor size="xs" c="dimmed" onClick={() => onLog(stack.lastJob!)}>{formatRelative(stack.lastJob.createdAt)}</Anchor>
          </Group>
        ) : (
          <Text size="xs" c="dimmed">–</Text>
        )}
      </Table.Td>
      <Table.Td ta="right">
        {can.operate && stack.type !== "kubernetes" && (
          <Tooltip label={why ?? t("stacks.blockFreeze")} disabled={!blocked} multiline maw={280}>
            <Button size="compact-xs" variant="light" color={stack.updateAvailable ? "blue" : undefined} leftSection={<IconCloudDownload size={14} />}
              loading={busy} disabled={!canUpdate || blocked} onClick={onUpdate}>
              {t("stacks.update")}
            </Button>
          </Tooltip>
        )}
      </Table.Td>
    </Table.Tr>
  );
}
