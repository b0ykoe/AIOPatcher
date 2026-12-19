import { useCallback, useEffect, useState } from "react";
import { Link, useNavigate } from "react-router";
import { Alert, Anchor, Badge, Button, Card, Group, Modal, SimpleGrid, Stack, Table, Text, ThemeIcon, Tooltip, UnstyledButton, useMatches } from "@mantine/core";
import {
  IconAlertOctagon, IconBolt, IconBrandDocker, IconCalendarTime, IconCalendarX, IconCamera, IconClock, IconFlame, IconFlask, IconHandStop, IconHomeCog, IconHourglass,
  IconPackageImport, IconPlayerPlay, IconPlus, IconRefresh, IconServer2, IconServerCog, IconSettings, IconShieldCheck, IconTemplate, IconUrgent, IconUsersGroup, IconWorld,
} from "@tabler/icons-react";
import { useElementSize } from "@mantine/hooks";
import { useTranslation } from "react-i18next";
import { useSiteScope } from "../siteScope";
import { api, describeRequester, describeWindow, formatRelative, formatWindowStart, isActiveRun, type HostSummary, type Runbook, type RunbookWave, type RunSummary } from "../api";
import { t as tGlobal } from "../i18n";
import { useCan } from "../App";
import { AssignPlanModal } from "../components/plans/AssignPlanModal";
import { ExcludedHostsCard } from "../components/plans/ExcludedHostsCard";
import { QuickPlanModal } from "../components/plans/QuickPlanModal";
import { isReactiveTemplate, templateTarget, type TemplateKey } from "../components/plans/planTemplates";
import { describeTrigger } from "../components/plans/triggers";
import { RunStatusBadge } from "../components/RunStatusBadge";
import { CardTitle, confirmAction, EmptyState, notifyError, notifySuccess, PageHeader } from "../components/ui";

const templates: { key: TemplateKey; icon: typeof IconHomeCog; color: string }[] = [
  { key: "homelab", icon: IconHomeCog, color: "violet" },
  { key: "security", icon: IconShieldCheck, color: "teal" },
  { key: "testFirst", icon: IconFlask, color: "cyan" },
  { key: "proxmox", icon: IconServer2, color: "orange" },
  { key: "hypervisor", icon: IconServerCog, color: "grape" },
  { key: "containers", icon: IconBrandDocker, color: "blue" },
  { key: "emergency", icon: IconFlame, color: "red" },
  { key: "critical", icon: IconAlertOctagon, color: "orange" },
  { key: "exposed", icon: IconWorld, color: "pink" },
  { key: "catchUp", icon: IconCalendarX, color: "violet" },
  { key: "nightReboot", icon: IconRefresh, color: "yellow" },
  { key: "newImages", icon: IconPackageImport, color: "blue" },
  { key: "containerEmergency", icon: IconUrgent, color: "red" },
];

/** Patch-Pläne: was wann (oder bei welchem Ereignis) und in welcher Reihenfolge aktualisiert wird. */
export function PlansPage() {
  const { t } = useTranslation();
  const can = useCan();
  const navigate = useNavigate();
  const [plans, setPlans] = useState<Runbook[] | null>(null);
  const [runs, setRuns] = useState<RunSummary[]>([]);
  const [hosts, setHosts] = useState<HostSummary[]>([]);
  const [templateOpen, setTemplateOpen] = useState(false);
  const [assignOpen, setAssignOpen] = useState(false);
  const [quickOpen, setQuickOpen] = useState(false);
  const { scoped, fresh } = useSiteScope();
  const { ref: gridRef, width: gridWidth } = useElementSize();

  const load = useCallback(async () => {
    const [p, r, h] = await Promise.all([api.get<Runbook[]>(scoped("/api/runbooks")), api.get<RunSummary[]>(scoped("/api/runbook-runs?limit=15")), api.get<HostSummary[]>(scoped("/api/hosts"))]);
    fresh(() => {
      setPlans(p);
      setRuns(r);
      setHosts(h);
    })();
  }, [scoped, fresh]);

  useEffect(() => {
    void load();
    const timer = setInterval(() => void load(), 15000);
    return () => clearInterval(timer);
  }, [load]);

  const unplanned = hosts.filter((h) => !h.planId && !h.planExcluded && h.status !== "Revoked");

  const start = (plan: Runbook, members: number) =>
    confirmAction({
      title: t("plans.startTitle", { name: plan.name }),
      message: [
        t(plan.target === "Containers" ? "plans.startTextContainers" : "plans.startText", { groups: plan.waves.length, hosts: members }),
        plan.waves.some((w) => w.includePortainerStacks) ? t("plans.startTextStacks") : null,
        plan.waves.some((w) => w.runAppScripts) ? t("plans.startTextApps") : null,
      ].filter(Boolean).join(" "),
      confirmLabel: t("plans.startConfirm"),
      onConfirm: async () => {
        try {
          const run = await api.post<RunSummary>(`/api/runbooks/${plan.id}/runs`);
          notifySuccess(t("runbooks.started"));
          navigate(`/runs/${run.id}`);
        } catch (e) {
          notifyError(e, t("runbooks.startFailed"));
        }
      },
    });

  // Freigabe direkt von der Plan-Karte: Der Lauf wartet, bis jemand zustimmt.
  const approve = (run: RunSummary) =>
    confirmAction({
      title: t("plans.approveTitle", { plan: run.runbookName, wave: run.currentWaveName ?? "" }),
      message: t("plans.approveText"),
      confirmLabel: t("plans.approve"),
      onConfirm: async () => {
        try {
          await api.post(`/api/runbook-runs/${run.id}/approve`);
          notifySuccess(t("run.approved"));
          void load();
        } catch (e) {
          notifyError(e);
        }
      },
    });

  return (
    <>
      <PageHeader
        title={t("hubs.plans")}
        description={t("plans.description")}
        actions={can.operate && (
          <Group gap="xs">
            <Button variant="light" leftSection={<IconBolt size={16} />} onClick={() => setQuickOpen(true)}>{t("plans.quick")}</Button>
            <Button variant="gradient" className="gradient-button" leftSection={<IconPlus size={16} />} onClick={() => setTemplateOpen(true)}>
              {t("plans.new")}
            </Button>
          </Group>
        )}
      />

      <Stack gap="md">
        {unplanned.length > 0 && plans && plans.length > 0 && (
          <Alert color="yellow" icon={<IconUsersGroup size={18} />} title={t("plans.unplannedTitle", { count: unplanned.length })}>
            <Group justify="space-between" gap="xs" wrap="wrap">
              <Text size="sm">{unplanned.slice(0, 8).map((h) => h.name).join(", ")}{unplanned.length > 8 ? " …" : ""}</Text>
              {can.operate && <Button size="compact-xs" variant="light" color="yellow" onClick={() => setAssignOpen(true)}>{t("plans.assignShort")}</Button>}
            </Group>
          </Alert>
        )}

        {plans && plans.length === 0 ? (
          <Card>
            <EmptyState icon={<IconCalendarTime size={28} />} title={t("plans.noneTitle")} text={t("plans.noneText")}
              action={can.operate && (
                <Group mt="sm" gap="xs" justify="center">
                  <Button variant="light" leftSection={<IconBolt size={16} />} onClick={() => setQuickOpen(true)}>{t("plans.quick")}</Button>
                  <Button variant="gradient" className="gradient-button" onClick={() => setTemplateOpen(true)}>{t("plans.chooseTemplate")}</Button>
                </Group>
              )} />
          </Card>
        ) : (
          <div ref={gridRef} className="card-grid card-grid-wide card-grid-fit">
            {plans?.map((plan, i) => {
              const active = plan.lastRun && isActiveRun(plan.lastRun.status) ? plan.lastRun : null;
              const members = plan.waves.reduce((n, w) => n + w.members.length, 0);
              const containers = plan.target === "Containers";
              const reaction = plan.reaction;
              const badges = (containers || reaction) && (
                <>
                  {containers && <Badge size="sm" color="gray" leftSection={<IconBrandDocker size={12} />}>Docker</Badge>}
                  {reaction && (
                    <Tooltip label={t(reaction.enabled ? "plans.reactiveHint" : "plans.disarmedHint")} multiline maw={320}>
                      <Badge size="sm" color={reaction.enabled ? "violet" : "gray"} leftSection={<IconBolt size={12} />}>
                        {t(reaction.enabled ? "plans.badgeReactive" : "plans.badgeDisarmed")}
                      </Badge>
                    </Tooltip>
                  )}
                </>
              );
              return (
                <Card key={plan.id} style={i === plans.length - 1 ? { gridColumn: `span ${lastCardSpan(plans.length, gridWidth)}` } : undefined}>
                  <CardTitle actions={plan.lastRun && <RunStatusBadge size="sm" run={plan.lastRun} />}
                    badge={badges && <Group gap={4} wrap="nowrap" style={{ flexShrink: 0 }} visibleFrom="sm">{badges}</Group>}>{plan.name}</CardTitle>
                  {/* Auf dem Handy eine eigene Zeile, sonst bleibt vom Namen nichts übrig */}
                  {badges && <Group gap={4} mb="xs" hiddenFrom="sm">{badges}</Group>}
                  {reaction ? (
                    <Stack gap={4}>
                      <Group gap={6} wrap="nowrap" align="flex-start">
                        <IconBolt size={14} color="var(--mantine-color-violet-4)" style={{ flexShrink: 0, marginTop: 4 }} />
                        <Text size="sm">{reaction.triggers.map(describeTrigger).join(" · ")}</Text>
                      </Group>
                      <Group gap={6} wrap="nowrap">
                        <IconClock size={14} color="var(--mantine-color-violet-4)" />
                        <Text size="sm">
                          {plan.schedule.enabled ? describeWindow(plan.schedule) : t("plans.anytime")}
                          {reaction.delayHours > 0 ? " · " + t("plans.delayShort", { hours: reaction.delayHours }) : ""}
                        </Text>
                      </Group>
                    </Stack>
                  ) : plan.schedule.enabled ? (
                    <Group gap={6} wrap="nowrap">
                      <IconClock size={14} color="var(--mantine-color-violet-4)" />
                      <Text size="sm">{describeWindow(plan.schedule)}</Text>
                    </Group>
                  ) : <Text size="sm" c="dimmed">{t("plans.manualOnly")}</Text>}

                  {/* Gruppen in Reihenfolge */}
                  <Stack gap={6} my="sm">
                    {plan.waves.map((w) => (
                      <Group key={w.id} gap="xs" wrap="nowrap" align="flex-start">
                        <ThemeIcon size={22} radius="xl" variant="light"><Text size="xs" fw={800}>{w.order}</Text></ThemeIcon>
                        <div style={{ minWidth: 0, flex: 1 }}>
                          <Group gap={6} wrap="wrap">
                            <Text size="sm" fw={600}>{w.name}</Text>
                            <Tooltip label={w.members.map((m) => m.name).join(", ") || t("plans.noMembers")} multiline maw={360}>
                              <Badge size="sm" color={w.members.length ? "violet" : "gray"}>{t("plans.hostCount", { count: w.members.length })}</Badge>
                            </Tooltip>
                            {w.includeOthers && <Badge size="sm" variant="outline" color="gray">{t("plans.badgeOthers")}</Badge>}
                            {w.memberTags && <Badge size="sm" variant="outline" color="gray">#{w.memberTags.replaceAll(",", " #")}</Badge>}
                          </Group>
                          <Group gap="xs" mt={2} wrap="wrap">
                            <Text size="xs" c="dimmed">
                              {containers ? describeContainers(w) : w.scope === "Security" ? t("jobType.security") : t("jobType.all")}
                            </Text>
                            {w.allowReboot && <Flag icon={IconRefresh} label={t("plans.flagReboot")} />}
                            {w.snapshotBeforePatch && <Flag icon={IconCamera} label={t("plans.flagSnapshot")} />}
                            {w.requireApproval && <Flag icon={IconHandStop} label={t("plans.flagApproval")} />}
                            {w.pauseAfterMinutes && <Flag icon={IconHourglass} label={t("plans.flagPause", { minutes: w.pauseAfterMinutes })} />}
                          </Group>
                        </div>
                      </Group>
                    ))}
                  </Stack>

                  {reaction && reaction.waitingHosts > 0 && (
                    <Group gap={6} wrap="nowrap" align="flex-start" mb="xs">
                      <IconHourglass size={14} color="var(--mantine-color-yellow-6)" style={{ flexShrink: 0, marginTop: 2 }} />
                      <div style={{ minWidth: 0 }}>
                        <Text size="xs" lineClamp={2}>{reaction.waitingReason}</Text>
                        {plan.schedule.lastWindowNote && <Text size="xs" c="dimmed">{plan.schedule.lastWindowNote}</Text>}
                      </div>
                    </Group>
                  )}
                  <Text size="xs" c="dimmed">
                    {[
                      !reaction && plan.schedule.enabled && plan.schedule.nextWindowStart ? t("plans.next", { start: formatWindowStart(plan.schedule.nextWindowStart) }) : null,
                      plan.lastRun ? t("runbooks.lastRun", { when: formatRelative(plan.lastRun.createdAt) }) : reaction ? t("plans.neverTriggered") : null,
                      !reaction && !plan.lastRun ? plan.schedule.lastWindowNote : null,
                    ].filter(Boolean).join(" · ")}
                  </Text>

                  <Group mt="sm" gap="xs">
                    {/* Wartet der Lauf auf eine Freigabe, steht sie hier - sonst sucht man sie auf der Lauf-Seite. */}
                    {active?.status === "WaitingApproval" && can.operate && (
                      <Button size="compact-xs" variant="light" color="violet" leftSection={<IconShieldCheck size={12} />} onClick={() => approve(active)}>
                        {t("plans.approve")}
                      </Button>
                    )}
                    {active ? (
                      <Button component={Link} to={`/runs/${active.id}`} size="compact-xs" variant={active.status === "WaitingApproval" ? "subtle" : "light"} color="cyan"
                        leftSection={<span className="dot dot-live" />}>{t("runbooks.openActive")}</Button>
                    ) : can.operate && (
                      <Button size="compact-xs" variant="light" leftSection={<IconPlayerPlay size={12} />} onClick={() => start(plan, members)} disabled={members === 0}>{t("plans.runNow")}</Button>
                    )}
                    <Button component={Link} to={`/auto-patch/plans/${plan.id}`} size="compact-xs" variant="subtle" leftSection={<IconSettings size={12} />}>
                      {can.operate ? t("common.edit") : t("runbooks.show")}
                    </Button>
                  </Group>
                </Card>
              );
            })}
          </div>
        )}

        {plans && plans.length > 0 && <ExcludedHostsCard hosts={hosts} onChanged={() => void load()} />}

        {runs.length > 0 && (
          <Card p={0}>
            <CardTitle inset>{t("runbooks.recentRuns")}</CardTitle>
            <Table.ScrollContainer minWidth={760}>
              <Table>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>{t("hubs.plans")}</Table.Th>
                    <Table.Th>{t("jobs.colStatus")}</Table.Th>
                    <Table.Th>{t("runbooks.colProgress")}</Table.Th>
                    <Table.Th>{t("runbooks.colStarted")}</Table.Th>
                    <Table.Th>{t("jobs.colBy")}</Table.Th>
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {runs.map((r) => (
                    <Table.Tr key={r.id}>
                      <Table.Td><Anchor component={Link} to={`/runs/${r.id}`} fw={600} size="sm">{r.runbookName}</Anchor></Table.Td>
                      <Table.Td style={{ whiteSpace: "nowrap" }}><RunStatusBadge size="sm" run={r} /></Table.Td>
                      <Table.Td>
                        <Text size="sm" style={{ fontVariantNumeric: "tabular-nums" }}>
                          {t("runbooks.succeededOf", { done: r.succeeded, total: r.total })}
                          {r.failed > 0 ? t("runbooks.failedCount", { count: r.failed }) : ""}
                          {r.skipped > 0 ? t("runbooks.skippedCount", { count: r.skipped }) : ""}
                        </Text>
                      </Table.Td>
                      <Table.Td><Text size="sm" c="dimmed">{formatRelative(r.createdAt)}</Text></Table.Td>
                      <Table.Td>
                        <Tooltip label={r.triggerReason} disabled={!r.triggerReason} multiline maw={420}>
                          <Text size="sm" c="dimmed" span>{describeRequester(r.requestedBy)}</Text>
                        </Tooltip>
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          </Card>
        )}
      </Stack>

      <TemplatePicker opened={templateOpen} onClose={() => setTemplateOpen(false)} />
      <QuickPlanModal opened={quickOpen} onClose={() => setQuickOpen(false)} onDone={() => void load()} hostIds={unplanned.map((h) => h.id)} />
      <AssignPlanModal opened={assignOpen} onClose={() => setAssignOpen(false)} onDone={() => void load()} hostIds={unplanned.map((h) => h.id)} hosts={unplanned} />
    </>
  );
}

function Flag({ icon: Icon, label }: { icon: typeof IconRefresh; label: string }) {
  return (
    <Group gap={4} wrap="nowrap">
      <Icon size={12} opacity={0.7} />
      <Text size="xs" c="dimmed">{label}</Text>
    </Group>
  );
}

/** Die letzte Karte füllt eine angefangene Reihe auf (keine Lücke). Maße wie .card-grid-wide: ab 30rem je Spalte, Abstand md. */
function lastCardSpan(count: number, width: number): number {
  const columns = Math.max(1, Math.floor((width + 16) / (480 + 16)));
  const rest = count % columns;
  return count < columns || rest === 0 ? 1 : columns - rest + 1;
}

/** "Alle mit neuem Image" bzw. die Muster der Gruppe */
function describeContainers(w: RunbookWave): string {
  const list = (patterns: string) => patterns.split(",").join(", ");
  return [
    w.containerInclude ? tGlobal("plans.containersOnly", { list: list(w.containerInclude) }) : tGlobal("plans.containersAll"),
    w.containerExclude ? tGlobal("plans.containersExcept", { list: list(w.containerExclude) }) : null,
    w.includePortainerStacks ? tGlobal("plans.withPortainerStacks") : null,
    w.runAppScripts ? tGlobal("plans.withAppScripts") : null,
  ].filter(Boolean).join(", ");
}

/** Neuer Plan: Vorlage wählen (füllt den Editor vor) oder leer beginnen. */
export function TemplatePicker({ opened, onClose }: { opened: boolean; onClose: () => void }) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const [quick, setQuick] = useState(false);
  const pickerCols = useMatches({ base: 1, sm: 2 });
  const pick = (key: TemplateKey | null) => {
    onClose();
    navigate(key ? `/auto-patch/plans/new?template=${key}` : "/auto-patch/plans/new");
  };
  return (
    <>
    <Modal opened={opened} onClose={onClose} title={<Text fw={800}>{t("plans.chooseTemplate")}</Text>} size="xl">
      <UnstyledButton onClick={() => { onClose(); setQuick(true); }} className="template-card" mb="md" w="100%">
        <Group gap="sm" wrap="nowrap" align="flex-start">
          <ThemeIcon size={40} radius="md" variant="gradient"><IconBolt size={22} /></ThemeIcon>
          <div>
            <Text fw={700}>{t("plans.quickTitle")}</Text>
            <Text size="sm" c="dimmed">{t("plans.quickCard")}</Text>
          </div>
        </Group>
      </UnstyledButton>
      <Stack gap="md">
        {[false, true].map((reactive) => {
          const list = templates.filter((x) => isReactiveTemplate(x.key) === reactive);
          return (
            <div key={String(reactive)}>
              <Group gap={6} mb="xs">
                {reactive ? <IconBolt size={16} /> : <IconCalendarTime size={16} />}
                <Text size="sm" fw={600}>{t(reactive ? "plans.startByEvent" : "plans.startBySchedule")}</Text>
                <Text size="xs" c="dimmed">{t(reactive ? "plans.pickEventHint" : "plans.pickScheduleHint")}</Text>
              </Group>
              <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="md">
                {list.map(({ key, icon: Icon, color }, i) => (
                  <UnstyledButton key={key} onClick={() => pick(key)} className="template-card"
                    // Letzte Vorlage bei ungerader Anzahl über beide Spalten (keine Lücke)
                    style={pickerCols === 2 && list.length % 2 === 1 && i === list.length - 1 ? { gridColumn: "span 2" } : undefined}>
                    <Group gap="sm" wrap="nowrap" align="flex-start">
                      <ThemeIcon size={40} radius="md" variant="light" color={color}><Icon size={22} /></ThemeIcon>
                      <div>
                        <Group gap={6}>
                          <Text fw={700}>{t(`plans.tpl.${key}.name`)}</Text>
                          {templateTarget(key) === "Containers" && <Badge size="sm" color="gray">Docker</Badge>}
                        </Group>
                        <Text size="sm" c="dimmed">{t(`plans.tpl.${key}.text`)}</Text>
                      </div>
                    </Group>
                  </UnstyledButton>
                ))}
              </SimpleGrid>
            </div>
          );
        })}
      </Stack>
      <Group justify="flex-end" mt="md">
        <Button variant="subtle" leftSection={<IconTemplate size={16} />} onClick={() => pick(null)}>{t("plans.startEmpty")}</Button>
      </Group>
    </Modal>
    <QuickPlanModal opened={quick} onClose={() => setQuick(false)} onDone={() => navigate("/auto-patch")} />
    </>
  );
}
