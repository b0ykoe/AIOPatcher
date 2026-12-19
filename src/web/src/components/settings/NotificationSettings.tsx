import { useCallback, useEffect, useState } from "react";
import {
  ActionIcon,
  Alert,
  Badge,
  Button,
  Card,
  Checkbox,
  Chip,
  Group,
  Loader,
  Modal,
  NumberInput,
  PasswordInput,
  SegmentedControl,
  Select,
  SimpleGrid,
  Stack,
  Switch,
  Text,
  TextInput,
  ThemeIcon,
  UnstyledButton,
  Tooltip,
} from "@mantine/core";
import {
  IconBell,
  IconBrandDiscord,
  IconBrandSlack,
  IconBrandTelegram,
  IconEdit,
  IconMail,
  IconPlus,
  IconSend,
  IconTrash,
  IconWebhook,
} from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import type { TFunction } from "i18next";
import {
  api,
  formatRelative,
  digestOptions,
  importantEvents,
  notificationEvents,
  type ChannelConfig,
  type ChannelType,
  type NotificationChannel,
  type NotificationStyle,
  type NotificationEvent,
  type Site,
} from "../../api";
import type { RemoteSiteItem } from "../../sharing";
import { confirmAction, EmptyState, errorText, notifyError, notifySuccess } from "../ui";
import { GuidePanel } from "../GuidePanel";
import { NotificationPreview } from "./NotificationPreview";

const channelTypes: ChannelType[] = ["Ntfy", "Email", "Webhook", "Discord", "Slack", "Telegram"];

const typeIcon: Record<ChannelType, typeof IconBell> = {
  Ntfy: IconBell,
  Email: IconMail,
  Webhook: IconWebhook,
  Discord: IconBrandDiscord,
  Slack: IconBrandSlack,
  Telegram: IconBrandTelegram,
};

const defaultEvents: NotificationEvent[] = ["JobFailed", "HostOffline", "RunTriggered", "RunNeedsAttention", "RunFinished", "KevDetected", "FixAvailable", "ContainerStopped", "MonitoringDisconnected", "BackupProblem"];

export function NotificationSettings() {
  const { t } = useTranslation();
  const [channels, setChannels] = useState<NotificationChannel[] | null>(null);
  const [sites, setSites] = useState<Site[]>([]);
  const [remoteSites, setRemoteSites] = useState<RemoteSiteItem[]>([]);
  const [editing, setEditing] = useState<NotificationChannel | "new" | null>(null);
  const [picking, setPicking] = useState(false);
  const [newType, setNewType] = useState<ChannelType>("Ntfy");

  const [loadError, setLoadError] = useState<string | null>(null);

  const load = useCallback(() => {
    api
      .get<NotificationChannel[]>("/api/notification-channels")
      .then((list) => {
        setChannels(list);
        setLoadError(null);
      })
      .catch((e) => setLoadError(errorText(e)));
  }, []);

  useEffect(() => {
    load();
    void api.get<Site[]>("/api/sites").then(setSites).catch(() => {});
    void api.get<RemoteSiteItem[]>("/api/remote-sites").then(setRemoteSites).catch(() => {});
  }, [load]);

  const test = async (c: NotificationChannel) => {
    try {
      await api.post(`/api/notification-channels/${c.id}/test`);
      notifySuccess(t("notifications.testSent"), c.name);
    } catch (e) {
      notifyError(e);
    }
    load();
  };

  const toggle = async (c: NotificationChannel) => {
    try {
      await api.put(`/api/notification-channels/${c.id}`, { ...c, enabled: !c.enabled });
    } catch (e) {
      notifyError(e);
    }
    load();
  };

  const remove = (c: NotificationChannel) =>
    confirmAction({
      title: t("notifications.deleteTitle", { name: c.name }),
      message: t("notifications.deleteText"),
      confirmLabel: t("common.delete"),
      danger: true,
      onConfirm: async () => {
        try {
          await api.delete(`/api/notification-channels/${c.id}`);
        } catch (e) {
          notifyError(e);
        }
        load();
      },
    });

  return (
    <Stack gap="md">
      <Group justify="space-between">
        <Text size="sm" c="dimmed" maw={640}>
          {t("notifications.intro")}
        </Text>
        <Button variant="gradient" className="gradient-button" leftSection={<IconPlus size={16} />} onClick={() => setPicking(true)}>
          {t("notifications.add")}
        </Button>
      </Group>

      {loadError && <Alert color="red">{loadError}</Alert>}
      {channels === null && !loadError && <Loader size="sm" />}
      {channels && channels.length === 0 && (
        <Card>
          <EmptyState icon={<IconBell size={28} />} title={t("notifications.noneTitle")} text={t("notifications.noneText")} />
        </Card>
      )}

      <div className="card-grid card-grid-wide">
        {channels?.map((c) => {
          const Icon = typeIcon[c.type];
          return (
            <Card key={c.id} opacity={c.enabled ? 1 : 0.6}>
              <Group justify="space-between" wrap="nowrap" align="flex-start">
                <Group gap="sm" wrap="nowrap">
                  <ThemeIcon variant="light" size="lg">
                    <Icon size={20} />
                  </ThemeIcon>
                  <div>
                    <Text fw={700}>{c.name}</Text>
                    <Text size="xs" c="dimmed">
                      {t(`notifications.type${c.type}`)} · {c.remoteSiteId
                        ? `${remoteSites.find((r) => r.id === c.remoteSiteId)?.name ?? "?"} (${t("sharing.badgeShared")})`
                        : c.siteId ? sites.find((s) => s.id === c.siteId)?.name ?? "?" : t("notifications.allSites")}
                    </Text>
                  </div>
                </Group>
                <Switch checked={c.enabled} onChange={() => void toggle(c)} aria-label={t("notifications.enabled")} />
              </Group>
              <Group gap={4} mt="sm">
                {c.digestMinutes > 0 && (
                  <Badge size="xs" color="violet" variant="outline">{t("notifications.digestBadge", { time: digestLabel(t, c.digestMinutes) })}</Badge>
                )}
                {c.events.map((e) => (
                  <Badge key={e} size="xs">
                    {t(`notificationEvents.${e}`)}
                  </Badge>
                ))}
              </Group>
              {c.lastError ? (
                <Text size="xs" c="red" mt="xs" lineClamp={2}>
                  {c.lastError}
                </Text>
              ) : (
                c.lastSentAt && (
                  <Text size="xs" c="dimmed" mt="xs">
                    {t("notifications.lastSent", { when: formatRelative(c.lastSentAt) })}
                  </Text>
                )
              )}
              <Group gap="xs" mt="sm" justify="flex-end">
                <Button size="compact-xs" variant="light" leftSection={<IconSend size={14} />} onClick={() => void test(c)}>
                  {t("notifications.test")}
                </Button>
                <Tooltip label={t("common.edit")}>
                  <ActionIcon onClick={() => setEditing(c)} aria-label={t("common.edit")}>
                    <IconEdit size={18} />
                  </ActionIcon>
                </Tooltip>
                <Tooltip label={t("common.delete")}>
                  <ActionIcon color="red" onClick={() => remove(c)} aria-label={t("common.delete")}>
                    <IconTrash size={18} />
                  </ActionIcon>
                </Tooltip>
              </Group>
            </Card>
          );
        })}
      </div>

      <ChannelTypePicker opened={picking} onClose={() => setPicking(false)} onPick={(type) => { setPicking(false); setNewType(type); setEditing("new"); }} />
      <ChannelModal channel={editing} initialType={newType} sites={sites} remoteSites={remoteSites} onClose={() => setEditing(null)} onSaved={load} />
    </Stack>
  );
}

/** Neuer Kanal: erst die Art wählen (mit kurzer Erklärung), dann das passende Formular samt Anleitung. */
export function ChannelTypePicker({ opened, onClose, onPick }: { opened: boolean; onClose: () => void; onPick: (type: ChannelType) => void }) {
  const { t } = useTranslation();
  return (
    <Modal opened={opened} onClose={onClose} size="lg" title={<Text fw={800}>{t("notifications.pickTitle")}</Text>}>
      <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="sm">
        {channelTypes.map((type) => {
          const Icon = typeIcon[type];
          return (
            <UnstyledButton key={type} className="template-card" onClick={() => onPick(type)}>
              <Group gap="sm" wrap="nowrap" align="flex-start">
                <ThemeIcon variant="light" size={36} radius="md"><Icon size={20} /></ThemeIcon>
                <div>
                  <Text fw={700}>{t(`notifications.type${type}`)}</Text>
                  <Text size="xs" c="dimmed">{t(`notifications.pick${type}`)}</Text>
                </div>
              </Group>
            </UnstyledButton>
          );
        })}
      </SimpleGrid>
    </Modal>
  );
}

export function ChannelModal({ channel, sites, remoteSites = [], onClose, onSaved, initialType = "Ntfy" }: {
  channel: NotificationChannel | "new" | null; sites: Site[]; remoteSites?: RemoteSiteItem[]; onClose: () => void; onSaved: () => void; initialType?: ChannelType;
}) {
  const { t } = useTranslation();
  const [name, setName] = useState("");
  const [type, setType] = useState<ChannelType>("Ntfy");
  const [siteId, setSiteId] = useState<string | null>(null);
  const [events, setEvents] = useState<string[]>(defaultEvents);
  const [config, setConfig] = useState<ChannelConfig>({});
  const [style, setStyle] = useState<NotificationStyle>("Standard");
  const [digestMinutes, setDigestMinutes] = useState(0);
  const [instantEvents, setInstantEvents] = useState<string[]>(importantEvents);
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  useEffect(() => {
    if (!channel) return;
    if (channel === "new") {
      setName("");
      setType(initialType);
      setSiteId(null);
      setEvents(defaultEvents);
      setConfig({ smtpPort: 587, smtpSecurity: "StartTls" });
      setStyle("Standard");
      setDigestMinutes(0);
      setInstantEvents(importantEvents);
    } else {
      setName(channel.name);
      setType(channel.type);
      // Geteilte Site einer anderen Instanz als "remote:<id>" in derselben Auswahl
      setSiteId(channel.remoteSiteId ? `remote:${channel.remoteSiteId}` : channel.siteId);
      setEvents(channel.events);
      setConfig(channel.config);
      setStyle(channel.style ?? "Standard");
      setDigestMinutes(channel.digestMinutes ?? 0);
      setInstantEvents(channel.instantEvents ?? importantEvents);
    }
    setError(null);
  }, [channel, initialType]);

  const set = (patch: Partial<ChannelConfig>) => setConfig((c) => ({ ...c, ...patch }));
  const field = (key: keyof ChannelConfig) => ({
    value: (config[key] as string | null | undefined) ?? "",
    onChange: (e: React.ChangeEvent<HTMLInputElement>) => set({ [key]: e.currentTarget.value }),
  });

  const save = async () => {
    setBusy(true);
    setError(null);
    const remote = siteId?.startsWith("remote:") ? siteId.slice("remote:".length) : null;
    const body = { name, type, enabled: channel === "new" ? true : channel?.enabled ?? true, events, siteId: remote ? null : siteId, remoteSiteId: remote, config, style,
      digestMinutes, instantEvents };
    try {
      if (channel === "new") await api.post("/api/notification-channels", body);
      else if (channel) await api.put(`/api/notification-channels/${channel.id}`, body);
      notifySuccess(t("common.saved"));
      onClose();
      onSaved();
    } catch (e) {
      setError(errorText(e));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Modal opened={channel !== null} onClose={onClose} size="lg" title={<Text fw={800}>{channel === "new" ? t("notifications.add") : t("notifications.edit")}</Text>}>
      <Stack gap="md">
        <Group grow align="flex-start">
          <TextInput label={t("sitesPage.name")} value={name} onChange={(e) => setName(e.currentTarget.value)} placeholder={t("notifications.namePlaceholder")} data-autofocus />
          <Select
            label={t("notifications.type")}
            data={channelTypes.map((ct) => ({ value: ct, label: t(`notifications.type${ct}`) }))}
            value={type}
            onChange={(v) => v && setType(v as ChannelType)}
            allowDeselect={false}
          />
        </Group>

        {type === "Ntfy" && (
          <>
            <PasswordInput label={t("notifications.ntfyUrl")} description={t("notifications.ntfyUrlHint")} placeholder="https://ntfy.sh/aiopatcher-…" {...field("url")} />
            <PasswordInput label={t("notifications.ntfyToken")} {...field("token")} />
          </>
        )}
        {(type === "Discord" || type === "Slack") && (
          <PasswordInput label={t("notifications.webhookUrl")} description={t(type === "Discord" ? "notifications.discordHint" : "notifications.slackHint")} {...field("url")} />
        )}
        {type === "Webhook" && (
          <>
            <PasswordInput label={t("notifications.webhookUrl")} {...field("url")} />
            <PasswordInput label={t("notifications.webhookSecret")} description={t("notifications.webhookSecretHint")} {...field("secret")} />
          </>
        )}
        {type === "Telegram" && (
          <Group grow align="flex-start">
            <PasswordInput label={t("notifications.botToken")} description={t("notifications.botTokenHint")} {...field("token")} />
            <TextInput label={t("notifications.chatId")} {...field("chatId")} />
          </Group>
        )}
        {type === "Email" && (
          <>
            <Group grow align="flex-start">
              <TextInput label={t("notifications.smtpHost")} placeholder="smtp.example.com" {...field("smtpHost")} />
              <NumberInput label={t("notifications.smtpPort")} value={config.smtpPort ?? 587} onChange={(v) => set({ smtpPort: typeof v === "number" ? v : null })} min={1} max={65535} />
              <Select
                label={t("notifications.smtpSecurity")}
                data={[
                  { value: "StartTls", label: "STARTTLS" },
                  { value: "None", label: t("notifications.smtpNone") },
                ]}
                value={config.smtpSecurity ?? "StartTls"}
                onChange={(v) => set({ smtpSecurity: v })}
                allowDeselect={false}
              />
            </Group>
            <Group grow align="flex-start">
              <TextInput label={t("notifications.smtpUser")} {...field("smtpUser")} />
              <PasswordInput label={t("notifications.smtpPassword")} {...field("smtpPassword")} />
            </Group>
            <Group grow align="flex-start">
              <TextInput label={t("notifications.from")} placeholder="aiopatcher@example.com" {...field("from")} />
              <TextInput label={t("notifications.to")} description={t("notifications.toHint")} {...field("to")} />
            </Group>
          </>
        )}

        {type === "Webhook" ? (
          <Text size="xs" c="dimmed">{t("notifications.styleWebhook")}</Text>
        ) : (
          <div>
            <Text size="sm" fw={500} mb={6}>{t("notifications.style")}</Text>
            <SegmentedControl fullWidth value={style} onChange={(v) => setStyle(v as NotificationStyle)}
              data={(["Short", "Standard", "Detailed", "Rich"] as const).map((s) => ({ value: s, label: t(`notifications.style${s}`) }))} />
            <Text size="xs" c="dimmed" mt={6}>
              {t(`notifications.styleHint${style}`)}{style === "Rich" ? ` ${t(`notifications.styleRich${type}`)}` : ""}
            </Text>
          </div>
        )}

        <NotificationPreview type={type} style={style} digestAvailable={digestMinutes > 0} />

        <Select
          label={t("notifications.site")}
          data={[
            { value: "", label: t("notifications.allSites") },
            ...sites.map((s) => ({ value: s.id, label: s.name })),
            ...(remoteSites.length > 0
              ? [{ group: t("sharing.sharedWithMe"), items: remoteSites.map((r) => ({ value: `remote:${r.id}`, label: `${r.name} (${r.instanceName})` })) }]
              : []),
          ]}
          description={remoteSites.length > 0 ? t("sharing.notifySiteHint") : undefined}
          value={siteId ?? ""}
          onChange={(v) => setSiteId(v || null)}
          allowDeselect={false}
        />

        <Select
          label={t("notifications.delivery")}
          description={digestMinutes > 0 ? t("notifications.deliveryDigestHint") : t("notifications.deliveryInstantHint")}
          data={digestOptions.map((m) => ({ value: String(m), label: m === 0 ? t("notifications.deliveryInstant") : t("notifications.deliveryDigest", { time: digestLabel(t, m) }) }))}
          value={String(digestMinutes)}
          onChange={(v) => setDigestMinutes(Number(v ?? 0))}
          allowDeselect={false}
        />

        <div>
          <Text size="sm" fw={500} mb={digestMinutes > 0 ? 2 : 6}>
            {t("notifications.events")}
          </Text>
          {digestMinutes > 0 && <Text size="xs" c="dimmed" mb={6}>{t("notifications.instantHint")}</Text>}
          <Checkbox.Group value={events} onChange={setEvents}>
            <SimpleGrid cols={{ base: 1, sm: 2 }} spacing="xs">
              {notificationEvents.map((e) => (
                <Group key={e} gap={6} wrap="nowrap" justify="space-between">
                  <Checkbox value={e} label={t(`notificationEvents.${e}`)} />
                  {digestMinutes > 0 && events.includes(e) && (
                    <Chip size="xs" variant="light" color="red" checked={instantEvents.includes(e)}
                      onChange={(on) => setInstantEvents((list) => (on ? [...list, e] : list.filter((x) => x !== e)))}>
                      {t("notifications.instant")}
                    </Chip>
                  )}
                </Group>
              ))}
            </SimpleGrid>
          </Checkbox.Group>
        </div>

        <GuidePanel topic={type} defaultOpen={channel === "new"} />
        {error && <Alert color="red">{error}</Alert>}
        <Group justify="flex-end">
          <Button variant="default" onClick={onClose}>
            {t("common.cancel")}
          </Button>
          <Button variant="gradient" className="gradient-button" loading={busy} onClick={() => void save()} disabled={!name.trim() || events.length === 0}>
            {t("common.save")}
          </Button>
        </Group>
      </Stack>
    </Modal>
  );
}

/** "15 Min." bzw. "1 Std." für die Sammelzeit. */
function digestLabel(t: TFunction, minutes: number) {
  return minutes < 60 ? t("notifications.minutes", { count: minutes }) : t("notifications.hours", { count: minutes / 60 });
}
