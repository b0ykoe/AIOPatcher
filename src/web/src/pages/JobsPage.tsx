import { useEffect, useState } from "react";
import { Button, Card, Group, Loader, SegmentedControl, Text } from "@mantine/core";
import { IconChevronDown } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { useSiteScope } from "../siteScope";
import { useUrlValue } from "../urlState";
import { api, isActiveJob, type Job } from "../api";
import { JobTable } from "../components/JobTable";
import { PageHeader } from "../components/ui";

/** Erste Seite und Schrittweite von „mehr laden“; mehr als 2000 Jobs liefert der Server nicht. */
const pageSize = 200;
const maxJobs = 2000;

export function JobsPage() {
  const { t } = useTranslation();
  const [jobs, setJobs] = useState<Job[] | null>(null);
  const [limit, setLimit] = useState(pageSize);
  const [filter, setFilter] = useUrlValue<string>("filter", "all", ["all", "active", "auto", "failed"]);
  const { scoped, fresh } = useSiteScope();

  useEffect(() => {
    const load = () => void api.get<Job[]>(scoped(`/api/jobs?limit=${limit}`)).then(fresh(setJobs)).catch(() => {});
    load();
    const timer = setInterval(load, 5000);
    return () => clearInterval(timer);
  }, [scoped, fresh, limit]);

  const shown = jobs?.filter((j) =>
    filter === "active" ? isActiveJob(j.status) : filter === "auto" ? j.requestedBy === "scheduler" : filter === "failed" ? j.status === "Failed" || j.status === "Rejected" || j.status === "SucceededWithErrors" : true,
  );

  return (
    <>
      <PageHeader
        title={t("nav.jobs")}
        description={t("jobsPage.description")}
        actions={
          <SegmentedControl
            value={filter}
            onChange={setFilter}
            data={[
              { value: "all", label: t("jobsPage.filterAll") },
              { value: "active", label: t("jobsPage.filterActive") },
              { value: "auto", label: t("jobsPage.filterAuto") },
              { value: "failed", label: t("jobsPage.filterFailed") },
            ]}
          />
        }
      />
      <Card p={0}>
        {shown ? <JobTable jobs={shown} showHost /> : <Loader m="lg" />}
        {/* Die Liste zeigt die neuesten Jobs; vorher endete sie bei 200 ohne jeden Hinweis. */}
        {jobs && jobs.length >= limit && (
          <Group justify="center" px="md" py="sm">
            {limit < maxJobs ? (
              <Button size="xs" variant="light" leftSection={<IconChevronDown size={14} />} onClick={() => setLimit((l) => Math.min(l + pageSize, maxJobs))}>
                {t("jobsPage.loadMore", { count: pageSize })}
              </Button>
            ) : (
              <Text size="xs" c="dimmed">{t("jobsPage.limitReached", { count: maxJobs })}</Text>
            )}
          </Group>
        )}
      </Card>
    </>
  );
}
