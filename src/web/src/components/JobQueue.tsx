import { Alert, Anchor, Button, Group, Stack, Text } from "@mantine/core";
import { IconClockPause } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { Link } from "react-router";
import { api, describeJob, isActiveJob, type Job } from "../api";
import { useCan } from "../App";
import { t as translate } from "../i18n";
import { confirmAction, notifyError, notifySuccess } from "./ui";

/** Geplanten Job nach Rückfrage abbrechen (laufende lässt der Server nicht abbrechen). */
export const confirmCancelJob = (id: string, onDone: () => void) =>
  confirmAction({
    title: translate("jobPage.cancelTitle"),
    message: translate("jobPage.cancelText"),
    confirmLabel: translate("jobPage.cancelConfirm"),
    danger: true,
    onConfirm: async () => {
      try {
        await api.post(`/api/jobs/${id}/cancel`);
        notifySuccess(translate("jobPage.cancelled"));
      } catch (e) {
        notifyError(e);
      }
      onDone();
    },
  });

/** Rückmeldung nach dem Anlegen: Startet er gleich, oder sind auf dem Host vorher andere dran? */
export const notifyQueued = (job: Job) =>
  notifySuccess(translate("hostDetail.jobQueued"), job.ahead ? translate("jobs.waitsFor", { count: job.ahead }) : translate("hostDetail.jobQueuedText"));

/** Art des Jobs, dahinter kurz, worum es geht (solange er offen ist, steht das in summary). */
function JobLine({ job }: { job: Job }) {
  return (
    <Text size="sm" style={{ minWidth: 0 }}>
      <Anchor component={Link} to={`/jobs/${job.id}`} size="sm" fw={600}>{describeJob(job)}</Anchor>
      {job.summary && <Text span size="sm" c="dimmed"> · {job.summary}</Text>}
    </Text>
  );
}

/** Kopf einer Host-Seite: was auf dem Host gerade läuft und was danach kommt, in der Reihenfolge, in der es drankommt. */
export function HostJobQueue({ jobs, onChanged }: { jobs: Job[]; onChanged: () => void }) {
  const { t } = useTranslation();
  const can = useCan();
  const open = jobs
    .filter((j) => isActiveJob(j.status))
    .sort((a, b) => Number(b.status === "Running") - Number(a.status === "Running") || a.createdAt.localeCompare(b.createdAt));
  if (open.length === 0) return null;

  const [first, ...waiting] = open;
  const row = (job: Job, label: string) => (
    <Group key={job.id} justify="space-between" gap="xs" wrap="nowrap" align="flex-start">
      <Group gap={6} wrap="nowrap" align="flex-start" style={{ minWidth: 0 }}>
        <Text size="sm" style={{ flexShrink: 0 }}>{label}</Text>
        <JobLine job={job} />
      </Group>
      {job.status === "Queued" && can.operate && (
        <Button size="compact-xs" variant="subtle" color="red" style={{ flexShrink: 0 }} onClick={() => confirmCancelJob(job.id, onChanged)}>
          {t("common.cancel")}
        </Button>
      )}
    </Group>
  );

  return (
    <Alert color="cyan" icon={<span className="dot dot-live" />}>
      <Stack gap={4}>
        {row(first, first.status === "Running" ? t("hostDetail.jobActiveNow") : t("hostDetail.jobQueuedNow"))}
        {waiting.length > 0 && <Text size="xs" c="dimmed" mt={4}>{t("jobs.thenQueued", { count: waiting.length })}</Text>}
        {waiting.map((job, i) => row(job, `${i + 1}.`))}
      </Stack>
    </Alert>
  );
}

/** Job-Seite, solange der Job wartet: entweder auf den nächsten Abruf des Agents oder auf die Jobs davor. */
export function JobWaiting({ ahead }: { ahead: Job[] }) {
  const { t } = useTranslation();
  const running = ahead.filter((j) => j.status === "Running").length; // der laufende bekommt keine Nummer, wie auf der Host-Seite
  return (
    <Alert color="blue" icon={<IconClockPause size={18} />}>
      {ahead.length === 0 ? t("jobPage.waiting") : (
        <Stack gap={4}>
          <Text size="sm">{t("jobPage.waitingBehind", { count: ahead.length })}</Text>
          {ahead.map((job, i) => (
            <Group key={job.id} gap={6} wrap="nowrap" align="flex-start">
              <Text size="sm" style={{ flexShrink: 0 }}>{job.status === "Running" ? t("jobPage.runningNow") : `${i + 1 - running}.`}</Text>
              <JobLine job={job} />
            </Group>
          ))}
        </Stack>
      )}
    </Alert>
  );
}
