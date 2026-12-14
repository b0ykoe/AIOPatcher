import { Chip, Group, Select, Stack } from "@mantine/core";
import { TimeInput } from "@mantine/dates";
import { useTranslation } from "react-i18next";
import { weekdays } from "../../api";
import type { PlanDraft } from "./planTemplates";

type Window = Pick<PlanDraft, "scheduleDays" | "scheduleStart" | "scheduleDurationMinutes">;

/** Wochentage, Startzeit und Dauer: Zeitplan eines Plans bzw. das Fenster, in dem ein reaktiver starten darf. */
export function WindowFields({ value, onChange, timeZone }: { value: Window; onChange: (patch: Partial<Window>) => void; timeZone: string | null }) {
  const { t } = useTranslation();
  const days = weekdays.filter((d) => (value.scheduleDays & d.bit) !== 0).map((d) => String(d.bit));
  return (
    <Stack gap="md">
      <Chip.Group multiple value={days} onChange={(v) => onChange({ scheduleDays: v.reduce((sum, d) => sum + Number(d), 0) })}>
        <Group gap="xs">{weekdays.map((d) => <Chip key={d.bit} value={String(d.bit)} variant="filled" radius="md">{d.short}</Chip>)}</Group>
      </Chip.Group>
      <Group grow align="flex-start">
        <TimeInput label={t("autoPatch.start")} description={timeZone ? t("autoPatch.timeZone", { zone: timeZone }) : undefined}
          value={value.scheduleStart} onChange={(e) => onChange({ scheduleStart: e.currentTarget.value })} />
        <Select label={t("plans.window")} description={t("plans.windowHint")} value={String(value.scheduleDurationMinutes)} allowDeselect={false}
          onChange={(v) => v && onChange({ scheduleDurationMinutes: Number(v) })}
          data={[60, 120, 180, 240, 300, 360, 480, 720].map((m) => ({ value: String(m), label: t("autoPatch.durationHours", { count: m / 60 }) }))} />
      </Group>
    </Stack>
  );
}
