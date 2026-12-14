import { useEffect, useState } from "react";
import { Alert, Card, Group, NumberInput, SimpleGrid, Stack, Switch, TagsInput, Text, ThemeIcon } from "@mantine/core";
import { useElementSize } from "@mantine/hooks";
import { IconBolt, IconInfoCircle } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, type PlanTrigger, type TriggerPreview } from "../../api";
import { useCan } from "../../App";
import { FeatureOffHint, useFeatures } from "../../features";
import { CardTitle } from "../ui";
import { draftToRequest, type PlanDraft } from "./planTemplates";
import { isComplete, triggersFor, type TriggerDef } from "./triggers";

/** Auslöser eines reaktiven Plans wählen, mit Vorschau, was davon gerade schon zutrifft. */
export function TriggerCard({ draft, onChange }: { draft: PlanDraft; onChange: (patch: Partial<PlanDraft>) => void }) {
  const { t } = useTranslation();
  const { isOn } = useFeatures();
  const defs = triggersFor(draft.target);
  const { ref, width } = useElementSize();
  // Kacheln ab 15rem; die letzte füllt die Reihe auf (keine Lücke)
  const cols = Math.min(Math.max(1, Math.floor((width + 12) / (240 + 12))), draft.target === "Containers" ? 4 : 5);
  const rest = defs.length % cols;
  const lastSpan = rest === 0 ? 1 : cols - rest + 1;

  const toggle = (def: TriggerDef, on: boolean) => onChange({
    triggers: on
      ? [...draft.triggers, { kind: def.kind, value: def.value?.preset ?? null, pattern: def.pattern ? "" : null }]
      : draft.triggers.filter((x) => x.kind !== def.kind),
  });
  const patch = (kind: PlanTrigger["kind"], change: Partial<PlanTrigger>) =>
    onChange({ triggers: draft.triggers.map((x) => (x.kind === kind ? { ...x, ...change } : x)) });

  const usesCves = draft.triggers.some((x) => defs.find((d) => d.kind === x.kind)?.cve);
  return (
    <Card>
      <CardTitle description={t("plans.triggersHint")}
        actions={<Switch label={t("plans.triggersOn")} checked={draft.triggersEnabled} onChange={(e) => onChange({ triggersEnabled: e.currentTarget.checked })} />}>
        {t("plans.triggers")}
      </CardTitle>
      <Stack gap="md">
        <SimpleGrid ref={ref} cols={cols} spacing="sm">
          {defs.map((def, i) => {
            const current = draft.triggers.find((x) => x.kind === def.kind);
            const name = t(`plans.trigger.${def.kind}.name`);
            return (
              <div key={def.kind} className="template-card" data-selected={!!current || undefined} style={i === defs.length - 1 && lastSpan > 1 ? { gridColumn: `span ${lastSpan}` } : undefined}>
                <Stack gap="xs">
                  <Group gap="xs" wrap="nowrap" justify="space-between" align="flex-start">
                    <Group gap="xs" wrap="nowrap" align="flex-start" style={{ minWidth: 0 }}>
                      <ThemeIcon size={28} style={{ flexShrink: 0 }} variant="light" color={current ? "violet" : "gray"}><def.icon size={16} /></ThemeIcon>
                      <Text size="sm" fw={600} mt={4}>{name}</Text>
                    </Group>
                    <Switch mt={4} style={{ flexShrink: 0 }} checked={!!current} onChange={(e) => toggle(def, e.currentTarget.checked)} aria-label={name} />
                  </Group>
                  <Text size="xs" c="dimmed">{t(`plans.trigger.${def.kind}.text`)}</Text>
                  {current && def.value && (
                    <NumberInput size="xs" aria-label={name} min={def.value.min} max={def.value.max} step={def.value.step} decimalScale={def.value.decimals ?? 0}
                      prefix={t("plans.triggerFrom")} suffix={def.value.suffix === "percent" ? " %" : def.value.suffix === "days" ? t("plans.triggerDays") : ""}
                      value={current.value ?? ""} onChange={(v) => patch(def.kind, { value: typeof v === "number" ? v : null })} />
                  )}
                  {current && def.pattern && (
                    <TagsInput size="xs" aria-label={name} placeholder={current.pattern ? undefined : "openssh*, nginx*"} clearable acceptValueOnBlur
                      value={(current.pattern ?? "").split(",").filter(Boolean)} onChange={(v) => patch(def.kind, { pattern: v.join(",") })} />
                  )}
                </Stack>
              </div>
            );
          })}
        </SimpleGrid>

        {draft.target === "Containers" && usesCves && <Text size="xs" c="dimmed">{t("plans.containerCveHint")}</Text>}
        {usesCves && !isOn("CveLookup") && <FeatureOffHint feature="CveLookup" />}
        <TriggerPreviewAlert draft={draft} onChange={onChange} />
      </Stack>
    </Card>
  );
}

/** Was trifft jetzt schon zu? Gilt beim Speichern als bekannt, außer man will auch dafür starten. */
function TriggerPreviewAlert({ draft, onChange }: { draft: PlanDraft; onChange: (patch: Partial<PlanDraft>) => void }) {
  const { t } = useTranslation();
  const can = useCan();
  const [preview, setPreview] = useState<TriggerPreview | null>(null);
  const request = draftToRequest(draft);
  const ready = can.operate && draft.triggers.length > 0 && draft.triggers.every(isComplete);
  const key = JSON.stringify([request.target, request.triggers, request.waves]);

  useEffect(() => {
    if (!ready) {
      setPreview(null);
      return;
    }

    let stale = false;
    const timer = setTimeout(() => {
      api.post<TriggerPreview>("/api/runbooks/trigger-preview", request).then((p) => !stale && setPreview(p)).catch(() => !stale && setPreview(null));
    }, 400);
    return () => {
      stale = true;
      clearTimeout(timer);
    };
    // request steckt vollständig in key
  }, [key, ready]);

  if (draft.triggers.length === 0) return <Text size="sm" c="dimmed">{t("plans.triggersNone")}</Text>;
  if (!preview) return null;
  if (preview.hosts.length === 0) return <Text size="sm" c="dimmed">{t("plans.previewNone")}</Text>;
  return (
    <Alert color="blue" icon={<IconInfoCircle size={18} />} title={t("plans.previewTitle", { count: preview.hosts.length })}>
      <Stack gap="xs">
        <div>
          {preview.hosts.slice(0, 6).map((h) => (
            <Text key={h.id} size="sm"><b>{h.name}:</b> {h.details.slice(0, 3).join("; ")}{h.details.length > 3 ? ` +${h.details.length - 3}` : ""}</Text>
          ))}
          {preview.hosts.length > 6 && <Text size="sm">{t("overview.more", { count: preview.hosts.length - 6 })}</Text>}
        </div>
        {draft.triggersEnabled && (
          <>
            <Switch label={t("plans.triggerExisting")} checked={draft.triggerExisting} onChange={(e) => onChange({ triggerExisting: e.currentTarget.checked })} />
            <Group gap={6} wrap="nowrap" align="flex-start">
              <IconBolt size={14} style={{ flexShrink: 0, marginTop: 2 }} />
              <Text size="xs">{draft.triggerExisting ? t("plans.triggerExistingOn") : t("plans.triggerExistingOff")}</Text>
            </Group>
          </>
        )}
      </Stack>
    </Alert>
  );
}
