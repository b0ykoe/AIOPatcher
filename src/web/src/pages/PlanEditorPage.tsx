import { useEffect, useMemo, useState } from "react";
import { useNavigate, useParams, useSearchParams } from "react-router";
import {
  ActionIcon, Alert, Badge, Button, Card, Group, Loader, MultiSelect, NumberInput, SegmentedControl, Select, SimpleGrid, Stack, Switch,
  TagsInput, Text, TextInput, Textarea, ThemeIcon, Tooltip, useMatches,
} from "@mantine/core";
import { IconAlertTriangle, IconArrowDown, IconArrowUp, IconBolt, IconBrandDocker, IconCalendarTime, IconPlus, IconScript, IconServer, IconTrash, IconUsersGroup } from "@tabler/icons-react";
import { hostLabel } from "../hostOptions";
import { useTranslation } from "react-i18next";
import {
  api, failurePolicies, splitTags, type DockerHostStacks, type FailurePolicy, type HostSummary, type PatchScope, type PlanTarget, type Runbook, type ServerInfo, type Site,
  type StacksOverview,
} from "../api";
import { useCan } from "../App";
import { isStackUpdate } from "../containers";
import { FeatureOffHint, useFeatures } from "../features";
import { matchesApp, matchesContainer } from "../components/plans/containerPatterns";
import { draftToRequest, emptyGroup, emptyPlan, fromTemplate, templateTarget, type GroupDraft, type PlanDraft, type TemplateKey } from "../components/plans/planTemplates";
import { TriggerCard } from "../components/plans/TriggerCard";
import { triggersFor } from "../components/plans/triggers";
import { WindowFields } from "../components/plans/WindowFields";
import { RecipeState } from "../components/RecipeState";
import { CardTitle, confirmAction, DetailHeader, errorText, notifyError, notifySuccess } from "../components/ui";

/** Pläne, die sich Hosts mit diesem teilen müssten: dieselbe Art und nach Zeitplan. Reaktive stehen für sich. */
const sameLane = (plans: Runbook[], target: PlanTarget, reactive: boolean) =>
  reactive ? [] : plans.filter((p) => (p.target ?? "System") === target && !p.reaction);

/** Patch-Plan anlegen oder bearbeiten: oben was und wann (Zeitplan oder Ereignisse), darunter die Gruppen in Reihenfolge. */
export function PlanEditorPage() {
  const { t } = useTranslation();
  const can = useCan();
  const { isOn } = useFeatures();
  const segmentSize = useMatches({ base: "xs", sm: "sm" });
  const { id } = useParams();
  const [params] = useSearchParams();
  const isNew = !id || id === "new";
  const navigate = useNavigate();

  const [draft, setDraft] = useState<PlanDraft | null>(null);
  const [hosts, setHosts] = useState<HostSummary[]>([]);
  const [sites, setSites] = useState<Site[]>([]);
  const [knownTags, setKnownTags] = useState<string[]>([]);
  const [plans, setPlans] = useState<Runbook[]>([]);
  const [docker, setDocker] = useState<DockerHostStacks[] | null>(null);
  const [timeZone, setTimeZone] = useState<string | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    void (async () => {
      try {
        const [h, s, tags, all] = await Promise.all([
          api.get<HostSummary[]>("/api/hosts"), api.get<Site[]>("/api/sites"), api.get<string[]>("/api/tags"), api.get<Runbook[]>("/api/runbooks"),
        ]);
        setHosts(h);
        setSites(s);
        setKnownTags(tags);
        setPlans(all);
        if (isNew) {
          const template = params.get("template") as TemplateKey | null;
          const othersTaken = sameLane(all, template ? templateTarget(template) : "System", false).some((p) => p.waves.some((w) => w.includeOthers));
          setDraft(template ? fromTemplate(template, h, othersTaken) : othersTaken
            ? { ...emptyPlan(), groups: [emptyGroup(t("plans.groupAll"))] } : emptyPlan());
        } else {
          const rb = all.find((p) => p.id === id) ?? await api.get<Runbook>(`/api/runbooks/${id}`);
          setDraft({
            name: rb.name, description: rb.description ?? "", failurePolicy: rb.failurePolicy,
            scheduleEnabled: rb.schedule.enabled, scheduleDays: rb.schedule.days, scheduleStart: rb.schedule.start.slice(0, 5),
            scheduleDurationMinutes: rb.schedule.durationMinutes,
            target: rb.target ?? "System", reactive: !!rb.reaction, triggersEnabled: rb.reaction?.enabled ?? false, triggers: rb.reaction?.triggers ?? [],
            triggerDelayHours: rb.reaction?.delayHours ?? 0, triggerCooldownHours: rb.reaction?.cooldownHours ?? 12, ignoreFreezes: rb.reaction?.ignoreFreezes ?? false,
            triggerExisting: false,
            groups: rb.waves.map((w) => emptyGroup(w.name, {
              scope: w.scope, allowReboot: w.allowReboot, removeOldKernels: w.removeOldKernels, requireApproval: w.requireApproval, snapshotBeforePatch: w.snapshotBeforePatch,
              requireBackupWithinHours: w.requireBackupWithinHours, pauseAfterMinutes: w.pauseAfterMinutes, hostIds: w.hosts.map((x) => x.id),
              memberTags: w.memberTags ?? "", memberSiteId: w.memberSiteId, includeOthers: w.includeOthers,
              containerInclude: w.containerInclude ?? "", containerExclude: w.containerExclude ?? "", runAppScripts: w.runAppScripts ?? false,
              includePortainerStacks: w.includePortainerStacks ?? false,
            })),
          });
        }
        void api.get<ServerInfo>("/api/server-info").then((x) => setTimeZone(x.timeZone)).catch(() => {});
        void api.get<StacksOverview>("/api/stacks").then((x) => setDocker(x.hosts ?? [])).catch(() => {});
      } catch (e) {
        setError(errorText(e));
      }
    })();
  }, [id, isNew, params, t]);

  const active = useMemo(() => hosts.filter((h) => h.status !== "Revoked"), [hosts]);
  const hostOptions = useMemo(() => {
    const bySite = new Map<string, { value: string; label: string }[]>();
    // Gewählte Einträge zeigen nur das Label: bei mehreren Sites mit Site, damit gleichnamige Hosts unterscheidbar sind
    const multiSite = new Set(active.map((h) => h.siteName)).size > 1;
    for (const h of active) bySite.set(h.siteName, [...(bySite.get(h.siteName) ?? []), { value: h.id, label: hostLabel(h, multiSite) }]);
    return [...bySite.entries()].map(([group, items]) => ({ group, items }));
  }, [active]);

  if (error && !draft) return <Alert color="red">{error}</Alert>;
  if (!draft) return <Loader />;

  const set = (patch: Partial<PlanDraft>) => setDraft((d) => (d ? { ...d, ...patch } : d));
  const update = (key: string, patch: Partial<GroupDraft>) => set({ groups: draft.groups.map((g) => (g.key === key ? { ...g, ...patch } : g)) });
  const move = (index: number, delta: number) => {
    const groups = [...draft.groups];
    const [item] = groups.splice(index, 1);
    groups.splice(index + delta, 0, item);
    set({ groups });
  };

  const containers = draft.target === "Containers";
  /** "Alle übrigen" gibt es je Art nur einmal: abwählen, wenn vergeben; bei einem noch leeren neuen Plan einschalten, wenn frei. */
  const fitOthers = (groups: GroupDraft[], target: PlanTarget, reactive: boolean) => {
    const taken = sameLane(plans, target, reactive).some((p) => p.id !== id && p.waves.some((w) => w.includeOthers));
    if (taken) return groups.map((g) => ({ ...g, includeOthers: false }));
    const empty = groups.every((g) => g.hostIds.length === 0 && !g.memberTags && !g.memberSiteId && !g.includeOthers);
    return isNew && empty ? groups.map((g, i) => ({ ...g, includeOthers: i === 0 })) : groups;
  };
  const setTarget = (target: PlanTarget) => {
    const triggers = draft.triggers.filter((x) => triggersFor(target).some((d) => d.kind === x.kind));
    const defaultName = (g: GroupDraft) => g.name === t("plans.groupAll") || g.name === t("plans.groupDocker");
    set({
      target, triggers: draft.reactive && triggers.length === 0 ? [{ kind: "Kev" }] : triggers,
      groups: fitOthers(draft.groups.map((g) => ({
        ...g, name: defaultName(g) ? t(target === "Containers" ? "plans.groupDocker" : "plans.groupAll") : g.name,
      })), target, draft.reactive),
    });
  };
  const setReactive = (reactive: boolean) => set({
    reactive, triggersEnabled: reactive, scheduleEnabled: !reactive, triggers: reactive && draft.triggers.length === 0 ? [{ kind: "Kev" }] : draft.triggers,
    groups: fitOthers(draft.groups, draft.target, reactive),
  });

  const lane = sameLane(plans, draft.target, draft.reactive).filter((p) => p.id !== id);
  const othersElsewhere = lane.find((p) => p.waves.some((w) => w.includeOthers));
  const elsewhere = new Map(lane.flatMap((p) => p.waves.flatMap((w) => w.members.map((m) => [m.id, m.via] as const))));
  // Regeln und "alle übrigen" erfassen ausgenommene Hosts nicht, Container-Pläne nur Hosts mit Containern
  const eligible = (h: HostSummary) => !h.planExcluded && (!containers || !docker || docker.some((d) => d.id === h.id && d.containers.length > 0));

  /**
   * "Übrige hinzufügen": Hosts, die noch in keinem Plan dieser Art sind und in keiner Gruppe hier ausgewählt (ausgenommene
   * nicht), fest in die Auswahl übernehmen, statt den Schalter "Alle übrigen Hosts" einzuschalten.
   */
  const selectedHere = new Set(draft.groups.flatMap((g) => g.hostIds));
  const leftover = active.filter((h) => eligible(h) && !selectedHere.has(h.id) && !elsewhere.has(h.id));

  // Vorschau wie der Server: ausgewählt (auch in anderen Plänen) > Regeln > alle übrigen
  const preview = (() => {
    const result = new Map<string, HostSummary[]>();
    const taken = new Set<string>();
    for (const g of draft.groups) for (const hid of g.hostIds) taken.add(hid);
    for (const p of lane) for (const w of p.waves) for (const h of w.hosts) taken.add(h.id);
    for (const g of draft.groups) {
      const members = active.filter((h) => g.hostIds.includes(h.id));
      const tags = splitTags(g.memberTags.toLowerCase());
      if (tags.length > 0 || g.memberSiteId) {
        for (const h of active) {
          if (taken.has(h.id) || !eligible(h)) continue;
          const tagOk = tags.length === 0 || splitTags(h.tags).some((x) => tags.includes(x));
          const siteOk = !g.memberSiteId || h.siteId === g.memberSiteId;
          if (tagOk && siteOk) { members.push(h); taken.add(h.id); }
        }
      }
      result.set(g.key, members);
    }
    const others = draft.groups.find((g) => g.includeOthers);
    if (others) {
      const rest = active.filter((h) => eligible(h) && !taken.has(h.id) && (elsewhere.get(h.id) ?? "Others") === "Others");
      result.set(others.key, [...(result.get(others.key) ?? []), ...rest]);
    }
    return result;
  })();

  const save = async () => {
    setError(null);
    setBusy(true);
    const body = draftToRequest(draft);
    try {
      if (isNew) {
        await api.post<Runbook>("/api/runbooks", body);
        notifySuccess(t("plans.created"));
      } else {
        await api.put(`/api/runbooks/${id}`, body);
        notifySuccess(t("plans.saved"));
      }
      navigate("/auto-patch");
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  };

  const remove = () =>
    confirmAction({
      title: t("plans.deleteTitle", { name: draft.name }), message: t("plans.deleteText"), confirmLabel: t("common.delete"), danger: true,
      onConfirm: async () => {
        try {
          await api.delete(`/api/runbooks/${id}`);
          notifySuccess(t("plans.deleted"));
          navigate("/auto-patch");
        } catch (e) {
          notifyError(e);
        }
      },
    });

  // Container der Hosts einer Gruppe, die zu den Mustern passen; "offen" = neues Image, das der Plan einspielen kann
  const containersOf = (g: GroupDraft, members: HostSummary[]) =>
    (docker ?? []).filter((d) => members.some((h) => h.id === d.id)).flatMap((d) => d.containers).filter((c) => matchesContainer(g.containerInclude, g.containerExclude, c));
  // Apps mit eigenem Update-Skript auf diesen Hosts, je Compose-Projekt eine
  const appsOf = (g: GroupDraft, members: HostSummary[]) =>
    (docker ?? []).filter((d) => members.some((h) => h.id === d.id)).flatMap((d) => [...new Map(d.containers.flatMap((c) => {
      const project = c.compose?.split("/")[0] ?? c.name;
      return c.recipe && matchesApp(g.containerInclude, g.containerExclude, c.recipe.id, project)
        ? [[`${c.recipe.id}|${project}`, { key: `${d.id}|${c.recipe.id}|${project}`, host: d.name, recipe: c.recipe }] as const] : [];
    })).values()]);
  const patternOptions = [...new Set((docker ?? []).flatMap((d) => d.containers).flatMap((c) => [c.compose?.split("/")[0], c.name]).filter((x): x is string => !!x))].sort();

  return (
    <>
      <DetailHeader
        back={{ to: "/auto-patch", label: t("nav.autoPatch") }}
        title={isNew ? t("plans.new") : draft.name || t("hubs.plans")}
        subtitle={t("plans.editorDescription")}
        actions={can.operate && <>
          {!isNew && <Button variant="light" color="red" leftSection={<IconTrash size={16} />} onClick={remove}>{t("common.delete")}</Button>}
          <Button variant="gradient" className="gradient-button" loading={busy} onClick={() => void save()}>{t("common.save")}</Button>
        </>}
      />

      <fieldset disabled={!can.operate} style={{ border: 0, padding: 0, margin: 0, minWidth: 0 }}>
        <Stack gap="md">
          <div className="split-grid" style={{ alignItems: "stretch" }}>
            <Card>
              <Stack gap="md">
                <TextInput label={t("sitesPage.name")} placeholder={t("plans.namePlaceholder")} value={draft.name} onChange={(e) => set({ name: e.currentTarget.value })} required />
                <Textarea label={t("sitesPage.descriptionField")} autosize minRows={1} value={draft.description} onChange={(e) => set({ description: e.currentTarget.value })} />
                <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="md">
                  <div>
                    <Text size="sm" fw={500} mb={4}>{t("plans.target")}</Text>
                    <Tooltip label={t("plans.targetFixed")} disabled={isNew}>
                      <SegmentedControl fullWidth size={segmentSize} value={draft.target} disabled={!isNew} onChange={(v) => setTarget(v as PlanTarget)} data={[
                        { value: "System", label: <Choice icon={IconServer} label={t("plans.targetSystem")} /> },
                        { value: "Containers", label: <Choice icon={IconBrandDocker} label={t("plans.targetContainers")} /> },
                      ]} />
                    </Tooltip>
                  </div>
                  <div>
                    <Text size="sm" fw={500} mb={4}>{t("plans.startBy")}</Text>
                    <SegmentedControl fullWidth size={segmentSize} value={draft.reactive ? "event" : "schedule"} onChange={(v) => setReactive(v === "event")} data={[
                      { value: "schedule", label: <Choice icon={IconCalendarTime} label={t("plans.startBySchedule")} /> },
                      { value: "event", label: <Choice icon={IconBolt} label={t("plans.startByEvent")} /> },
                    ]} />
                  </div>
                </SimpleGrid>
                {containers && !isOn("AppUpdates") && <FeatureOffHint feature="AppUpdates" />}
                {containers && !isOn("ContainerChecks") && <FeatureOffHint feature="ContainerChecks" />}
                <Select label={t("plans.onFailure")} description={t(`plans.policyHint_${draft.failurePolicy}`)} allowDeselect={false}
                  data={failurePolicies.map((p) => ({ value: p, label: t(`plans.policy_${p}`) }))}
                  value={draft.failurePolicy} onChange={(v) => v && set({ failurePolicy: v as FailurePolicy })} />
              </Stack>
            </Card>

            {draft.reactive ? (
              <Card>
                <CardTitle description={t("plans.reactionHint")}>{t("plans.reaction")}</CardTitle>
                <Stack gap="md">
                  <Switch label={t("plans.onlyInWindow")} description={t("plans.onlyInWindowHint")} checked={draft.scheduleEnabled}
                    onChange={(e) => set({ scheduleEnabled: e.currentTarget.checked })} />
                  {draft.scheduleEnabled && <WindowFields value={draft} onChange={set} timeZone={timeZone} />}
                  <Group grow align="flex-start">
                    <NumberInput label={t("plans.delay")} description={t("plans.delayHint")} min={0} max={720} suffix={t("runbookEditor.hoursSuffix")}
                      value={draft.triggerDelayHours} onChange={(v) => set({ triggerDelayHours: typeof v === "number" ? v : 0 })} />
                    <NumberInput label={t("plans.cooldown")} description={t("plans.cooldownHint")} min={1} max={720} suffix={t("runbookEditor.hoursSuffix")}
                      value={draft.triggerCooldownHours} onChange={(v) => set({ triggerCooldownHours: typeof v === "number" ? v : 12 })} />
                  </Group>
                  <Switch label={t("plans.ignoreFreezes")} description={t("plans.ignoreFreezesHint")} checked={draft.ignoreFreezes}
                    onChange={(e) => set({ ignoreFreezes: e.currentTarget.checked })} />
                </Stack>
              </Card>
            ) : (
              <Card>
                <CardTitle actions={<Switch label={t("plans.scheduleAuto")} checked={draft.scheduleEnabled} onChange={(e) => set({ scheduleEnabled: e.currentTarget.checked })} />}>
                  {t("plans.schedule")}
                </CardTitle>
                {draft.scheduleEnabled ? <WindowFields value={draft} onChange={set} timeZone={timeZone} /> : <Text size="sm" c="dimmed">{t("plans.manualOnly")}</Text>}
              </Card>
            )}
          </div>

          {draft.reactive && <TriggerCard draft={draft} onChange={set} />}

          {draft.groups.map((g, index) => {
            const members = preview.get(g.key) ?? [];
            const matching = containers ? containersOf(g, members) : [];
            const outdated = matching.filter((c) => c.updateAvailable || (g.includePortainerStacks && isStackUpdate(c)));
            const stacks = [...new Set(matching.filter((c) => (g.includePortainerStacks ? c.portainer : isStackUpdate(c))).map((c) => c.portainer!.stack))];
            const apps = containers && g.runAppScripts ? appsOf(g, members) : [];
            return (
              <Card key={g.key}>
                <Group justify="space-between" mb="sm" wrap="nowrap">
                  <Group gap="xs" wrap="nowrap">
                    <ThemeIcon variant="gradient" radius="xl" size="md"><Text size="sm" fw={800} c="white">{index + 1}</Text></ThemeIcon>
                    <TextInput value={g.name} onChange={(e) => update(g.key, { name: e.currentTarget.value })} aria-label={t("plans.groupName")} w={240} />
                    <Tooltip label={members.map((h) => h.name).join(", ") || t("plans.noMembers")} multiline maw={360}>
                      <Badge size="sm" color={members.length ? "violet" : "gray"} leftSection={<IconUsersGroup size={12} />}>
                        {t("plans.hostCount", { count: members.length })}
                      </Badge>
                    </Tooltip>
                  </Group>
                  <Group gap={4} wrap="nowrap">
                    <ActionIcon onClick={() => move(index, -1)} disabled={index === 0} aria-label={t("runbookEditor.up")}><IconArrowUp size={16} /></ActionIcon>
                    <ActionIcon onClick={() => move(index, 1)} disabled={index === draft.groups.length - 1} aria-label={t("runbookEditor.down")}><IconArrowDown size={16} /></ActionIcon>
                    <Tooltip label={t("plans.removeGroup")}>
                      <ActionIcon color="red" onClick={() => set({ groups: draft.groups.filter((x) => x.key !== g.key) })} disabled={draft.groups.length === 1} aria-label={t("plans.removeGroup")}>
                        <IconTrash size={16} />
                      </ActionIcon>
                    </Tooltip>
                  </Group>
                </Group>

                <SimpleGrid cols={{ base: 1, lg: 2 }} spacing="md">
                  {/* Wer gehört dazu */}
                  <Stack gap="sm">
                    <Text size="sm" fw={600}>{t("plans.who")}</Text>
                    <MultiSelect label={t("plans.pickHosts")} description={t(draft.reactive ? "plans.pickHostsHintReactive" : containers ? "plans.pickHostsHintContainers" : "plans.pickHostsHint")} data={hostOptions} value={g.hostIds}
                      onChange={(v) => update(g.key, { hostIds: v })} searchable clearable hidePickedOptions
                      placeholder={g.hostIds.length ? undefined : t("plans.pickHostsPlaceholder")} />
                    <Group grow align="flex-start">
                      <TagsInput label={t("plans.byTag")} description={t("plans.byTagHint")} data={knownTags} value={splitTags(g.memberTags)}
                        onChange={(v) => update(g.key, { memberTags: v.join(",") })} clearable />
                      <Select label={t("plans.bySite")} placeholder={t("plans.anySite")} clearable data={sites.map((s) => ({ value: s.id, label: s.name }))}
                        value={g.memberSiteId} onChange={(v) => update(g.key, { memberSiteId: v })} />
                    </Group>
                    <Group gap="sm" wrap="wrap">
                      <Tooltip label={othersElsewhere ? t("plans.othersTaken", { name: othersElsewhere.name })
                        : t(draft.reactive ? "plans.othersHintReactive" : containers ? "plans.othersHintContainers" : "plans.othersHint")} multiline w={320}>
                        <div>
                          <Switch label={t("plans.includeOthers")} checked={g.includeOthers} disabled={!!othersElsewhere && !g.includeOthers}
                            onChange={(e) => set({ groups: draft.groups.map((x) => ({ ...x, includeOthers: x.key === g.key ? e.currentTarget.checked : false })) })} />
                        </div>
                      </Tooltip>
                      <Tooltip label={t("plans.addLeftoverHint")} multiline w={320}>
                        <Button size="compact-xs" variant="light" disabled={leftover.length === 0}
                          onClick={() => update(g.key, { hostIds: [...g.hostIds, ...leftover.map((h) => h.id)] })}>
                          {t("plans.addLeftover", { count: leftover.length })}
                        </Button>
                      </Tooltip>
                    </Group>
                  </Stack>

                  {/* Wie */}
                  <Stack gap="sm">
                    <Text size="sm" fw={600}>{t(containers ? "plans.howContainers" : "plans.how")}</Text>
                    {containers ? (
                      <>
                        <Group grow align="flex-start">
                          <TagsInput label={t("plans.containerInclude")} description={t("plans.containerIncludeHint")} data={patternOptions} clearable acceptValueOnBlur
                            value={splitTags(g.containerInclude)} onChange={(v) => update(g.key, { containerInclude: v.join(",") })} />
                          <TagsInput label={t("plans.containerExclude")} description={t("plans.containerExcludeHint")} data={patternOptions} clearable acceptValueOnBlur
                            value={splitTags(g.containerExclude)} onChange={(v) => update(g.key, { containerExclude: v.join(",") })} />
                        </Group>
                        <Text size="xs" c="dimmed">
                          {docker && (
                            <Tooltip label={outdated.map((c) => c.name).join(", ")} disabled={outdated.length === 0} multiline maw={360}>
                              <span>{t("plans.containerCount", { count: matching.length, outdated: outdated.length })} </span>
                            </Tooltip>
                          )}
                          {t("plans.containerLimits")}
                        </Text>
                        <Switch label={t("plans.portainerStacks")} checked={g.includePortainerStacks}
                          onChange={(e) => update(g.key, { includePortainerStacks: e.currentTarget.checked })}
                          description={<>
                            {t("plans.portainerStacksHint")}
                            {docker && (g.includePortainerStacks ? stacks.length === 0 : stacks.length > 0) && (
                              <Text span inherit display="block" mt={4} c={g.includePortainerStacks ? undefined : "orange"}>
                                {g.includePortainerStacks ? t("plans.portainerStacksNone") : t("plans.portainerStacksLeftOut", { names: stacks.join(", ") })}
                              </Text>
                            )}
                          </>} />
                        <Switch label={t("plans.appScripts")} description={t("plans.appScriptsHint")} checked={g.runAppScripts}
                          onChange={(e) => update(g.key, { runAppScripts: e.currentTarget.checked })} />
                        {g.runAppScripts && docker && (
                          <Alert color="blue" icon={<IconScript size={18} />}>
                            <Stack gap="xs">
                              {apps.length === 0 && <Text size="sm">{t("plans.appScriptsNone")}</Text>}
                              {apps.map((a) => (
                                <div key={a.key}>
                                  <Text size="sm"><b>{a.host}:</b> {a.recipe.app}</Text>
                                  <RecipeState recipe={a.recipe} />
                                </div>
                              ))}
                              {!g.snapshotBeforePatch && <Text size="xs" c="dimmed">{t("plans.appScriptsSnapshot")}</Text>}
                            </Stack>
                          </Alert>
                        )}
                      </>
                    ) : (
                      <>
                        <SegmentedControl size="xs" value={g.scope} onChange={(v) => update(g.key, { scope: v as PatchScope })}
                          data={[{ value: "Security", label: t("hostDetail.onlySecurity") }, { value: "All", label: t("jobType.all") }]} />
                        {draft.reactive && <Text size="xs" c="dimmed">{t("plans.reactiveScopeHint")}</Text>}
                        <Switch label={t("runbookEditor.allowReboot")} checked={g.allowReboot} onChange={(e) => update(g.key, { allowReboot: e.currentTarget.checked })} />
                        <Switch label={t("hostsPage.removeOldKernels")} description={t("hostsPage.removeOldKernelsHint")}
                          checked={g.removeOldKernels} onChange={(e) => update(g.key, { removeOldKernels: e.currentTarget.checked })} />
                      </>
                    )}
                    <Switch label={t("plans.approval")} description={t("plans.approvalHint")} checked={g.requireApproval} onChange={(e) => update(g.key, { requireApproval: e.currentTarget.checked })} />
                    <Switch label={t("runbookEditor.snapshot")} description={t("runbookEditor.snapshotHint")} checked={g.snapshotBeforePatch} onChange={(e) => update(g.key, { snapshotBeforePatch: e.currentTarget.checked })} />
                    <Group gap="sm" align="center">
                      <Switch label={t("runbookEditor.backupCheck")} checked={g.requireBackupWithinHours !== null}
                        onChange={(e) => update(g.key, { requireBackupWithinHours: e.currentTarget.checked ? 24 : null })} />
                      {g.requireBackupWithinHours !== null && (
                        <NumberInput size="xs" w={130} min={1} max={744} suffix={t("runbookEditor.hoursSuffix")} value={g.requireBackupWithinHours}
                          onChange={(v) => update(g.key, { requireBackupWithinHours: typeof v === "number" ? v : 24 })} aria-label={t("runbookEditor.backupCheck")} />
                      )}
                    </Group>
                    {index < draft.groups.length - 1 && (
                      <Group gap="sm" align="center">
                        <Switch label={t("plans.pauseAfter")} checked={g.pauseAfterMinutes !== null}
                          onChange={(e) => update(g.key, { pauseAfterMinutes: e.currentTarget.checked ? 60 : null })} />
                        {g.pauseAfterMinutes !== null && (
                          <NumberInput size="xs" w={130} min={1} max={1440} suffix=" min" value={g.pauseAfterMinutes}
                            onChange={(v) => update(g.key, { pauseAfterMinutes: typeof v === "number" ? v : 60 })} aria-label={t("plans.pauseAfter")} />
                        )}
                      </Group>
                    )}
                  </Stack>
                </SimpleGrid>
              </Card>
            );
          })}

          <Button variant="light" leftSection={<IconPlus size={16} />} disabled={draft.groups.length >= 20}
            onClick={() => set({ groups: [...draft.groups, emptyGroup(t("plans.groupN", { n: draft.groups.length + 1 }))] })}>
            {t("plans.addGroup")}
          </Button>

          {error && <Alert color="red" icon={<IconAlertTriangle size={18} />}>{error}</Alert>}
        </Stack>
      </fieldset>
    </>
  );
}

function Choice({ icon: Icon, label }: { icon: typeof IconServer; label: string }) {
  return (
    <Group gap={6} wrap="nowrap" justify="center">
      <Icon size={14} />
      <span>{label}</span>
    </Group>
  );
}
