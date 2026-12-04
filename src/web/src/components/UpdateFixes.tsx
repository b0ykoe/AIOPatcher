import { useState } from "react";
import { Alert, Button, Code, FileInput, Group, Modal, SegmentedControl, Stack, Text, TextInput, Tooltip } from "@mantine/core";
import { IconAlertTriangle, IconExternalLink, IconFileDownload, IconPackageImport, IconTool } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { useNavigate } from "react-router";
import { api, updateCatalogUrl, type AgentPolicyReport, type HostModule, type OsFamily } from "../api";
import { useCan } from "../App";
import { useFeatures } from "../features";
import { confirmAction, notifyError, notifySuccess } from "./ui";

/**
 * Gibt es die Knöpfe auf diesem Host? (Schalter an, Windows, Agent kennt updates.package, Modul nutzbar.) Ob der Host
 * es in seiner policy.json erlaubt, entscheidet nicht darüber: Sonst wüsste niemand, dass es die Funktion gibt. Die
 * Knöpfe sind dann abgeschaltet und nennen im Tooltip den Befehl für den Host.
 */
export function canFixUpdates(os: OsFamily, modules: HostModule[] | null | undefined, featureOn: boolean): boolean {
  const updates = modules?.find((m) => m.id === "updates");
  return featureOn && os === "Windows" && !!updates && updates.available && !updates.disabledLocally && !updates.disabledInDashboard
    && updates.actions.includes("package");
}

/**
 * Ein einzelnes Update-Paket aus dem Microsoft Update Catalog installieren: Datei hochladen oder den Download-Link
 * einfügen. Der Server hält die Datei vor, der Agent lädt sie über seinen Kanal, prüft die Prüfsumme und installiert
 * sie mit DISM. Für Updates, die immer wieder scheitern, weil ein Vorab-Paket fehlt (z. B. 0x800F0991).
 */
export function UpdatePackageModal({ hostId, kb, opened, onClose, onQueued }: {
  hostId: string;
  /** KB-Nummer des gescheiterten Updates, falls bekannt (Suche im Katalog ist dann vorbelegt) */
  kb?: string | null;
  opened: boolean;
  onClose: () => void;
  onQueued?: () => void;
}) {
  const { t } = useTranslation();
  const navigate = useNavigate();
  const [mode, setMode] = useState("file");
  const [file, setFile] = useState<File | null>(null);
  const [url, setUrl] = useState("");
  const [busy, setBusy] = useState(false);

  const close = () => {
    setFile(null);
    setUrl("");
    onClose();
  };

  const submit = async () => {
    setBusy(true);
    try {
      const query = `name=${encodeURIComponent(file?.name ?? "")}${kb ? `&kb=${encodeURIComponent(kb)}` : ""}`;
      const job = mode === "file" && file
        ? await api.upload<{ id: string }>(`/api/hosts/${hostId}/update-package/file?${query}`, file)
        : await api.post<{ id: string }>(`/api/hosts/${hostId}/update-package`, { url: url.trim(), kb });
      notifySuccess(t("updateFix.queued"));
      close();
      onQueued?.();
      void navigate(`/jobs/${job.id}`);
    } catch (e) {
      notifyError(e);
    } finally {
      setBusy(false);
    }
  };

  const ready = mode === "file" ? file !== null : /^https:\/\/\S+\.(msu|cab)$/i.test(url.trim());

  return (
    <Modal opened={opened} onClose={close} size="lg" title={<Text fw={800}>{t("updateFix.title")}</Text>}>
      <Stack gap="md">
        <Text size="sm" c="dimmed" maw={640}>{t("updateFix.intro")}</Text>

        <div>
          <Text size="xs" fw={700} tt="uppercase" style={{ letterSpacing: 0.6 }} c="dimmed">{t("updateFix.step1")}</Text>
          <Group gap="xs" mt={6}>
            <Button size="compact-sm" variant="light" component="a" href={updateCatalogUrl(kb ?? "")} target="_blank" rel="noreferrer"
              leftSection={<IconExternalLink size={14} />}>
              {kb ? t("updateFix.searchKb", { kb }) : t("updateFix.search")}
            </Button>
          </Group>
          <Text size="xs" c="dimmed" mt={6} maw={640}>{t("updateFix.step1Hint")}</Text>
        </div>

        <div>
          <Text size="xs" fw={700} tt="uppercase" style={{ letterSpacing: 0.6 }} c="dimmed" mb={6}>{t("updateFix.step2")}</Text>
          <SegmentedControl size="xs" value={mode} onChange={setMode}
            data={[{ value: "file", label: t("updateFix.modeFile") }, { value: "url", label: t("updateFix.modeUrl") }]} />
          {mode === "file" ? (
            <FileInput mt="sm" accept=".msu,.cab" clearable value={file} onChange={setFile} label={t("updateFix.fileLabel")}
              description={t("updateFix.fileHint")} placeholder="windows10.0-kb5050009-x64.msu" leftSection={<IconFileDownload size={16} />} />
          ) : (
            <TextInput mt="sm" value={url} onChange={(e) => setUrl(e.currentTarget.value)} label={t("updateFix.urlLabel")}
              description={t("updateFix.urlHint")} placeholder="https://catalog.s.download.windowsupdate.com/…/windows10.0-kb5050009-x64.msu" />
          )}
        </div>

        <Alert color="orange" icon={<IconAlertTriangle size={18} />} title={t("updateFix.warnTitle")}>
          <Text size="sm">{t("updateFix.warnText")}</Text>
          <Code block fz="xs" mt={6}>dism.exe /Online /Add-Package /PackagePath:&lt;Datei&gt; /Quiet /NoRestart</Code>
        </Alert>

        <Group justify="flex-end">
          <Button variant="default" onClick={close}>{t("common.cancel")}</Button>
          <Button color="orange" loading={busy} disabled={!ready} leftSection={<IconPackageImport size={16} />} onClick={() => void submit()}>
            {t("updateFix.install")}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/**
 * Updates-Reiter eines Windows-Hosts: Paket von Hand installieren und „Windows-Update reparieren“
 * (DISM /RestoreHealth + sfc /scannow). Nur für Admins, nur wenn Schalter, Agent und Host es erlauben.
 */
export function UpdateFixButtons({ hostId, os, modules, policy, onQueued }: {
  hostId: string;
  os: OsFamily;
  modules: HostModule[] | null | undefined;
  policy: AgentPolicyReport | null | undefined;
  onQueued: () => void;
}) {
  const { t } = useTranslation();
  const can = useCan();
  const { isOn } = useFeatures();
  const navigate = useNavigate();
  const [open, setOpen] = useState(false);
  if (!can.admin || !canFixUpdates(os, modules, isOn("UpdateFixes"))) return null;

  // Der Host hat es gemeldet: nicht freigegeben. Knöpfe bleiben sichtbar, aber abgeschaltet.
  const locked = policy?.allowUpdateFixes === false;

  const repair = () =>
    confirmAction({
      title: t("updateFix.repairTitle"),
      message: t("updateFix.repairConfirm"),
      confirmLabel: t("updateFix.repairStart"),
      onConfirm: async () => {
        try {
          const job = await api.post<{ id: string }>(`/api/hosts/${hostId}/update-repair`);
          notifySuccess(t("updateFix.repairQueued"));
          onQueued();
          void navigate(`/jobs/${job.id}`);
        } catch (e) {
          notifyError(e);
        }
      },
    });

  return (
    <>
      <Tooltip label={t("updateFix.locked")} disabled={!locked} multiline w={320} withArrow>
        <Button size="compact-xs" variant="light" color="orange" disabled={locked} leftSection={<IconPackageImport size={12} />}
          onClick={() => setOpen(true)}>
          {t("updateFix.button")}
        </Button>
      </Tooltip>
      <Tooltip label={locked ? t("updateFix.locked") : t("updateFix.repairHint")} multiline w={320} withArrow>
        <Button size="compact-xs" variant="light" color="yellow" disabled={locked} leftSection={<IconTool size={12} />} onClick={repair}>
          {t("updateFix.repairButton")}
        </Button>
      </Tooltip>
      <UpdatePackageModal hostId={hostId} opened={open} onClose={() => setOpen(false)} onQueued={onQueued} />
    </>
  );
}
