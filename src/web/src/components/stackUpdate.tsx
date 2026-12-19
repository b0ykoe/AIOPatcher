import { Stack, Text } from "@mantine/core";
import { api } from "../api";
import { t } from "../i18n";
import { confirmAction, notifyError, notifySuccess } from "./ui";

export interface StackToUpdate {
  integrationId: string;
  stackId: number;
  name: string;
  git: boolean;
  gitRef: string | null;
  /** Container im ganzen Stack */
  count: number;
  /** Namen der gestoppten: Portainer startet sie beim Ausrollen wieder */
  stopped: string[];
}

/** "Stack aktualisieren" über Portainer: überall dieselbe Rückfrage (Inventar → Stacks und Containers-Reiter). onDone auch nach einem Fehler. */
export function confirmStackUpdate(stack: StackToUpdate, onDone: (started: boolean) => void) {
  confirmAction({
    title: t("stacks.updateTitle", { name: stack.name }),
    message: (
      <Stack gap="xs">
        <Text size="sm">{stack.git ? t("stacks.updateTextGit", { ref: stack.gitRef ?? "–" }) : t("stacks.updateTextFile")}</Text>
        <Text size="sm">{t("stacks.updateTextRestart", { count: stack.count })}</Text>
        {stack.stopped.length > 0 && <Text size="sm">{t("stacks.updateTextStopped", { names: stack.stopped.join(", ") })}</Text>}
      </Stack>
    ),
    confirmLabel: t("stacks.update"),
    onConfirm: async () => {
      let started = false;
      try {
        await api.post(`/api/integrations/${stack.integrationId}/portainer/stacks/${stack.stackId}/update`);
        notifySuccess(t("stacks.updateStarted", { name: stack.name }));
        started = true;
      } catch (e) {
        notifyError(e);
      }
      onDone(started);
    },
  });
}
