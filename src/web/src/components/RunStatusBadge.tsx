import { Badge, type MantineColor, type MantineSize } from "@mantine/core";
import type { RunItemStatus, RunStatus, RunSummary } from "../api";
import { t } from "../i18n";

const runColors: Record<RunStatus, MantineColor> = {
  Running: "cyan",
  WaitingApproval: "violet",
  Paused: "yellow",
  Succeeded: "teal",
  Failed: "red",
  Cancelled: "gray",
};

const itemColors: Record<RunItemStatus, MantineColor> = {
  Pending: "gray",
  Preparing: "cyan",
  Running: "cyan",
  Verifying: "cyan",
  Succeeded: "teal",
  Failed: "red",
  Skipped: "orange",
};

/** Beendet, aber auf keinem Host gab es etwas zu tun: kein Fehler, aber auch kein Erfolg, hinter dem man Updates vermutet. */
export const nothingDone = (run: Pick<RunSummary, "status" | "succeeded">) => run.status === "Succeeded" && run.succeeded === 0;

/** size: Styleguide 7 – "sm" in Tabellen und Listen, Standard (md) nur im Kopf der Detailseite. */
export function RunStatusBadge({ run, size }: { run: Pick<RunSummary, "status" | "succeeded">; size?: MantineSize }) {
  if (nothingDone(run)) return <Badge size={size} color="gray">{t("runStatus.nothing")}</Badge>;
  return (
    <Badge size={size} color={runColors[run.status]} leftSection={run.status === "Running" ? <span className="dot dot-live" /> : undefined}>
      {t(`runStatus.${run.status}`)}
    </Badge>
  );
}

export function RunItemBadge({ status }: { status: RunItemStatus }) {
  return (
    <Badge size="sm" color={itemColors[status]} leftSection={status === "Running" || status === "Verifying" || status === "Preparing" ? <span className="dot dot-live" /> : undefined}>
      {t(`runItemStatus.${status}`)}
    </Badge>
  );
}
