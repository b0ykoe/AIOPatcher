import { useEffect, useRef, useState } from "react";
import { useNavigate, useParams } from "react-router";
import { Alert, Button, Card, Group, Loader, SimpleGrid, Stack, Text } from "@mantine/core";
import { IconCheck, IconClockPause, IconInfoCircle, IconPower, IconRefresh, IconTrash, IconX } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api, describeJob, describeRequester, formatDateTime, isActiveJob, type Job, type JobDetail, type JobLogLine } from "../api";
import { useCan } from "../App";
import { useFeatures } from "../features";
import { Console } from "../components/Console";
import { confirmAction, DetailHeader, errorText, JobStatusBadge, notifyError, notifySuccess } from "../components/ui";
import { JobUpdatesCard } from "../components/UpdateSummary";

export function JobPage() {
  const { t } = useTranslation();
  const can = useCan();
  const { isOn } = useFeatures();
  const navigate = useNavigate();
  const { id } = useParams();
  const [job, setJob] = useState<Job | null>(null);
  const [lines, setLines] = useState<JobLogLine[]>([]);
  const [error, setError] = useState<string | null>(null);
  const [acking, setAcking] = useState(false);
  const lastId = useRef(0);

  useEffect(() => {
    let cancelled = false;
    let timer: ReturnType<typeof setTimeout> | undefined;
    lastId.current = 0;
    setLines([]);

    // Live-Log: nur neue Zeilen holen, solange der Job aktiv ist.
    const poll = async () => {
      try {
        const detail = await api.get<JobDetail>(`/api/jobs/${id}?afterId=${lastId.current}`);
        if (cancelled) return;
        setJob(detail.job);
        if (detail.lines.length > 0) {
          lastId.current = detail.lines[detail.lines.length - 1].id;
          setLines((prev) => [...prev, ...detail.lines]);
        }
        if (isActiveJob(detail.job.status)) timer = setTimeout(poll, 2000);
      } catch (e) {
        if (!cancelled) setError(errorText(e));
      }
    };
    void poll();
    return () => {
      cancelled = true;
      clearTimeout(timer);
    };
  }, [id]);

  if (error) return <Alert color="red">{error}</Alert>;
  if (!job) return <Loader />;

  const cancel = () =>
    confirmAction({
      title: t("jobPage.cancelTitle"),
      message: t("jobPage.cancelText"),
      confirmLabel: t("jobPage.cancelConfirm"),
      danger: true,
      onConfirm: async () => {
        await api.post(`/api/jobs/${job.id}/cancel`);
        setJob({ ...job, status: "Cancelled" });
        notifySuccess(t("jobPage.cancelled"));
      },
    });

  const auto = job.requestedBy === "scheduler";
  const failedJob = job.status === "Failed" || job.status === "Rejected";
  // Abhaken und wieder oeffnen gehen ueber denselben Knopf; der Job selbst aendert sich dadurch nicht.
  const acknowledge = async () => {
    setAcking(true);
    try {
      const path = `/api/jobs/${job.id}/acknowledge`;
      if (job.acknowledgedAt) await api.delete(path);
      else await api.post(path);
      setJob({ ...job, acknowledgedAt: job.acknowledgedAt ? null : new Date().toISOString() });
      notifySuccess(t(job.acknowledgedAt ? "jobPage.unacked" : "jobPage.acked"));
    } catch (e) {
      notifyError(e);
    } finally {
      setAcking(false);
    }
  };

  // Nach einem Release-Upgrade sind zwei Schritte offen, die AIOPatcher bewusst nicht selbst tut.
  const queue = (type: "Reboot" | "Cleanup") => async () => {
    try {
      const next = await api.post<Job>(`/api/hosts/${job.hostId}/jobs`, { type });
      notifySuccess(t("hostDetail.jobQueued"), t("hostDetail.jobQueuedText"));
      navigate(`/jobs/${next.id}`);
    } catch (e) {
      notifyError(e, t("hostDetail.jobFailed"));
    }
  };

  const reboot = () =>
    confirmAction({
      title: t("jobPage.afterRebootTitle", { host: job.hostName }),
      message: t("jobPage.afterRebootText"),
      confirmLabel: t("jobPage.afterReboot"),
      danger: true,
      onConfirm: queue("Reboot"),
    });

  const cleanup = () =>
    confirmAction({
      title: t("jobPage.afterCleanupTitle", { host: job.hostName }),
      message: t("jobPage.afterCleanupText"),
      confirmLabel: t("jobPage.afterCleanup"),
      onConfirm: queue("Cleanup"),
    });

  // Noch einmal mit denselben Einstellungen: nach einem Fehlschlag der häufigste nächste Schritt.
  const repeatable = job.type === "Patch" || job.type === "Reboot" || job.type === "Scan";
  const featureOn = job.type === "Patch" ? isOn("PatchJobs") : job.type === "Reboot" ? isOn("Reboots") : true;
  const canRetry = can.operate && repeatable && featureOn && !isActiveJob(job.status);
  const retry = () =>
    confirmAction({
      title: t("jobPage.retryTitle", { job: describeJob(job) }),
      message: t("jobPage.retryText", { host: job.hostName }),
      confirmLabel: t("jobPage.retry"),
      onConfirm: async () => {
        try {
          const next = await api.post<Job>(`/api/hosts/${job.hostId}/jobs`, {
            type: job.type,
            scope: job.scope,
            allowReboot: job.allowReboot,
            removeOldKernels: job.removeOldKernels,
          });
          notifySuccess(t("hostDetail.jobQueued"), t("hostDetail.jobQueuedText"));
          navigate(`/jobs/${next.id}`);
        } catch (e) {
          notifyError(e, t("hostDetail.jobFailed"));
        }
      },
    });

  return (
    <>
      <DetailHeader
        back={{ to: `/hosts/${job.hostId}`, label: job.hostName }}
        title={describeJob(job)}
        status={<JobStatusBadge status={job.status} />}
        subtitle={`${job.hostName} · ${job.siteName}`}
        actions={
          <>
            {canRetry && (
              <Button variant="light" leftSection={<IconRefresh size={16} />} onClick={retry}>
                {t("jobPage.retry")}
              </Button>
            )}
            {job.status === "Queued" && can.operate && (
              <Button variant="light" color="red" leftSection={<IconX size={16} />} onClick={cancel}>
                {t("common.cancel")}
              </Button>
            )}
            {/* Gescheitert und abgearbeitet: abhaken, damit die Startseite Ruhe gibt (der Job bleibt wie er ist). */}
            {failedJob && can.operate && (
              <Button variant="light" color={job.acknowledgedAt ? "gray" : "teal"} leftSection={<IconCheck size={16} />} loading={acking}
                onClick={() => void acknowledge()}>
                {t(job.acknowledgedAt ? "jobPage.unack" : "jobPage.ack")}
              </Button>
            )}
          </>
        }
      />

      <Stack gap="md">
        {job.status === "Queued" && (
          <Alert color="blue" icon={<IconClockPause size={18} />}>
            {t("jobPage.waiting")}
          </Alert>
        )}
        {job.summary && (
          <Alert color={job.status === "Succeeded" ? "teal" : job.status === "Cancelled" ? "gray" : job.status === "Failed" ? "red" : "orange"} icon={<IconInfoCircle size={18} />}>
            {/* "Mit Fehlern erledigt" und "Abgelehnt" bleiben orange: erledigt, aber nicht vollstaendig. */}
            {job.summary}
          </Alert>
        )}

        {/* Nach einem geglückten Release-Upgrade: die zwei Schritte, die AIOPatcher absichtlich nicht selbst tut. */}
        {job.type === "ReleaseUpgrade" && job.status === "Succeeded" && can.operate && (
          <Card>
            <Text fw={700}>{t("jobPage.afterTitle")}</Text>
            <Text size="sm" c="dimmed" mt={4}>{t("jobPage.afterText")}</Text>
            <Group gap="sm" mt="md">
              <Button variant="light" color="red" leftSection={<IconPower size={16} />} disabled={!isOn("Reboots")}
                onClick={reboot}>
                {t("jobPage.afterReboot")}
              </Button>
              <Button variant="light" leftSection={<IconTrash size={16} />} disabled={!isOn("PatchJobs")}
                onClick={cleanup}>
                {t("jobPage.afterCleanup")}
              </Button>
            </Group>
          </Card>
        )}

        <SimpleGrid cols={{ base: 2, md: 4 }}>
          <Fact label={t("jobs.colHost")} value={job.hostName} sub={job.siteName} />
          <Fact label={t("jobPage.requestedBy")} value={auto ? "Auto-Patch" : describeRequester(job.requestedBy)} sub={auto && job.notAfter ? t("jobPage.startLatest", { date: formatDateTime(job.notAfter) }) : formatDateTime(job.createdAt)} />
          <Fact label={t("jobPage.runtime")} value={job.startedAt ? formatDateTime(job.startedAt) : t("jobPage.notStarted")} sub={job.finishedAt ? t("jobPage.until", { date: formatDateTime(job.finishedAt) }) : undefined} />
          <Fact label={t("jobType.reboot")} value={job.rebootPerformed ? t("jobPage.rebootDone") : job.allowReboot ? t("jobPage.rebootAllowed") : t("jobPage.rebootNotAllowed")} />
        </SimpleGrid>

        {job.type === "Patch" && (
          <JobUpdatesCard
            jobId={job.id}
            finished={!isActiveJob(job.status)}
            host={{ id: job.hostId, name: job.hostName, siteName: job.siteName }}
          />
        )}

        <Console title={`${job.hostName} · ${describeJob(job)}`} lines={lines} live={isActiveJob(job.status)} />
      </Stack>
    </>
  );
}

/** Kompakte Wertekachel: Überschrift-Label, Wert, Hinweis (Styleguide 5). */
function Fact({ label, value, sub }: { label: string; value: string; sub?: string }) {
  return (
    <Card>
      <Text size="xs" c="dimmed" tt="uppercase" fw={700} style={{ letterSpacing: 0.6 }}>
        {label}
      </Text>
      <Text fw={700} mt={4} lineClamp={1}>
        {value}
      </Text>
      {sub && (
        <Text size="xs" c="dimmed">
          {sub}
        </Text>
      )}
    </Card>
  );
}
