import { Alert, Badge, Stack, Text, Tooltip } from "@mantine/core";
import { IconShieldExclamation } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { formatDay, type Support } from "../api";

/**
 * Wie lange bekommt das laufende Release noch Sicherheitsupdates? Läuft alles, steht nur das Datum da; erst wenn es
 * eng wird, kommt ein Abzeichen. Die Daten stehen immer im Tooltip.
 * <p>
 * Nichts anzeigen heißt: kein Datum bekannt – andere Distribution, oder Proxmox mit seinem eigenen Zeitplan.
 * </p>
 */
export function SupportBadge({ support }: { support: Support | null | undefined }) {
  const { t } = useTranslation();
  if (!support) return null;

  const end = formatDay(support.end);
  const security = formatDay(support.securityEnd);
  const extendedEnd = formatDay(support.extendedEnd);
  const extension = support.extension ?? "";

  // Zwei Sätze: woran man ist, und was danach kommt (Debian LTS trägt von allein, Ubuntu Pro nur mit Anmeldung).
  const after = support.extendedEnd === null ? null
    : support.state === "Extended" ? t("support.carries", { name: extension, date: extendedEnd })
    : support.state === "Ended" ? (support.extensionIsPaid ? t("support.paidLeft", { name: extension, date: extendedEnd }) : null)
    : support.extensionIsPaid ? t("support.thenPaid", { name: extension, date: extendedEnd })
    : t("support.thenFree", { name: extension, date: extendedEnd });

  const state = support.state === "Ended" ? t("support.hintEnded", { date: end })
    : support.state === "Extended" ? t("support.hintExtended", { date: security })
    : support.state === "EndingSoon" ? t("support.hintSoon", { date: end, days: support.days })
    : t("support.hintSupported", { date: end });

  const hint = [support.release, [state, after].filter(Boolean).join(" ")].join(" · ");

  if (support.state === "Supported") {
    return (
      <Tooltip label={hint} multiline w={320} openDelay={300}>
        <Text size="xs" c="dimmed">{t("support.until", { date: end })}</Text>
      </Tooltip>
    );
  }

  const [color, label] = support.state === "Ended"
    ? ["red", t("support.ended")]
    : support.state === "EndingSoon"
      ? ["orange", t("support.soon")]
      : ["yellow", extension];

  return (
    <Tooltip label={hint} multiline w={320} openDelay={300}>
      <Badge size="sm" color={color}>{label}</Badge>
    </Tooltip>
  );
}

/**
 * Über der Liste: wie viele Hosts auf einem Release ohne Sicherheitsunterstützung laufen (und wie viele bald
 * dorthin kommen). Ohne solche Hosts bleibt der Hinweis weg.
 */
export function SupportAlert({ unsupported, ending }: { unsupported: number; ending: number }) {
  const { t } = useTranslation();
  if (unsupported === 0 && ending === 0) return null;

  const over = unsupported > 0;
  return (
    <Alert color={over ? "red" : "orange"} icon={<IconShieldExclamation size={18} />}>
      <Stack gap={2}>
        <Text size="sm" fw={600}>
          {over ? t("support.unsupportedTitle", { count: unsupported }) : t("support.endingTitle", { count: ending })}
        </Text>
        <Text size="sm">{over ? t("support.unsupportedText") : t("support.endingText")}</Text>
        {over && ending > 0 && <Text size="sm">{t("support.endingAlso", { count: ending })}</Text>}
      </Stack>
    </Alert>
  );
}
