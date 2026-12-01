import { Link, useLocation } from "react-router";
import { Alert, Button, Group, Text } from "@mantine/core";
import { IconHandStop, IconShieldCheck } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { api } from "../api";
import { useCan, useShell } from "../App";
import { confirmAction, notifyError, notifySuccess } from "./ui";

/**
 * Hinweis über jeder Seite, solange ein Lauf auf einen Menschen wartet: Freigabe vor einer Gruppe oder nach einem Fehler
 * angehalten. Beides hält den Plan an, auch über das nächste Wartungsfenster hinaus. Auf der Startseite und auf der Seite
 * des Laufs selbst steht es schon woanders, dort bleibt der Hinweis weg.
 */
export function AttentionBanner() {
  const { t } = useTranslation();
  const { overview, refreshOverview } = useShell();
  const can = useCan();
  const { pathname } = useLocation();

  const a = overview?.attention;
  if (!a || a.waitingApproval + a.paused === 0) return null;
  if (pathname === "/" || (a.runId && pathname === `/runs/${a.runId}`)) return null;

  // Freigaben zuerst: sie kosten nur einen Klick, angehaltene Läufe brauchen meist erst einen Blick.
  const approval = a.waitingApproval > 0;
  const count = approval ? a.waitingApproval : a.paused;
  const total = a.waitingApproval + a.paused;
  const color = approval ? "violet" : "yellow";
  const name = a.waveName ? `${a.planName} → ${a.waveName}` : a.planName;

  const approve = () =>
    confirmAction({
      title: t("simple.approveTitle", { plan: a.planName ?? "", wave: a.waveName ?? "" }),
      message: t("simple.approveText"),
      confirmLabel: t("simple.approveNow"),
      onConfirm: async () => {
        try {
          await api.post(`/api/runbook-runs/${a.runId}/approve`);
          notifySuccess(t("run.approved"));
          refreshOverview();
        } catch (e) {
          notifyError(e);
        }
      },
    });

  return (
    <Alert color={color} mb="md" icon={approval ? <IconShieldCheck size={18} /> : <IconHandStop size={18} />}>
      <Group justify="space-between" gap="xs" wrap="nowrap">
        <Text size="sm" fw={600} truncate>
          {approval ? t("simple.approvalTitle", { count }) : t("simple.pausedTitle", { count })}
          {total === 1 && name ? ` · ${name}` : ""}
        </Text>
        <Group gap="xs" wrap="nowrap" style={{ flexShrink: 0 }}>
          {approval && total === 1 && can.operate && a.runId && (
            <Button size="compact-xs" color={color} onClick={() => approve()}>{t("simple.approveNow")}</Button>
          )}
          <Button
            size="compact-xs"
            variant="light"
            color={color}
            component={Link}
            to={total === 1 && a.runId ? `/runs/${a.runId}` : "/auto-patch"}
          >
            {t("simple.showRun")}
          </Button>
        </Group>
      </Group>
    </Alert>
  );
}
