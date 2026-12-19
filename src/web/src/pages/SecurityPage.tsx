import { useCallback, useMemo, useState } from "react";
import { Link, useNavigate } from "react-router";
import { ActionIcon, Anchor, Badge, Button, Card, Group, HoverCard, Loader, Menu, SegmentedControl, SimpleGrid, Stack, Switch, Table, Text, TextInput, Tooltip } from "@mantine/core";
import { IconBug, IconDots, IconEye, IconEyeOff, IconFlame, IconPackage, IconSearch, IconShieldCheck, IconShieldOff, IconShieldSearch } from "@tabler/icons-react";
import { useTranslation } from "react-i18next";
import { useSiteScope } from "../siteScope";
import { useUrlFlag, useUrlText, useUrlValue } from "../urlState";
import { useReload } from "../reload";
import { api, formatDateTime } from "../api";
import { useCan } from "../App";
import { useFeatures } from "../features";
import { confirmAction, EmptyState, notifyError, notifySuccess, PageHeader, StatCard } from "../components/ui";
import { AckModal, containerRemedy, hasNewImage, isActive, openStateKey, StateBadge, urgencyColor, type VulnContainer, type VulnHost, type VulnState } from "../components/VulnActions";
import { KevAside } from "../components/UpdateBadges";
import { cvssColor, epssColor, pct } from "../severity";


/** Ergebnis von "Container aktualisieren": je Host ein Job, dazu was uebersprungen wurde. */
interface UpdateContainersResult {
  jobs: { hostId: string; hostName: string; jobId: string; containers: string[] }[];
  skipped: { hostId: string; hostName: string; reason: string }[];
  /** Stacks, die Portainer dafür neu ausrollt */
  stacks?: string[] | null;
}

interface Vulnerability {
  cve: string;
  isKev: boolean;
  kevName: string | null;
  kevRansomware: boolean;
  kevDateAdded: string | null;
  epss: number | null;
  epssPercentile: number | null;
  cvss: number | null;
  fixAvailable: boolean;
  sources: string[];
  hosts: VulnHost[];
  containers: VulnContainer[];
  acknowledged: boolean;
  /** nur für ältere geteilte Instanzen ohne state, siehe notRelevant */
  unimportant: boolean;
  /** steckt nur in Containern, die nicht laufen: gerade nicht angreifbar, zählt nicht */
  inactive?: boolean;
  /** was sich tun lässt, über alles, was noch offen ist */
  state?: VulnState;
}

/** Container, die wirklich betroffen sind: laufende; bei einer Lücke, die nur in gestoppten steckt, eben diese. */
const countingContainers = (v: Vulnerability): VulnContainer[] => (v.containers ?? []).filter((c) => v.inactive || isActive(c));

/**
 * Betroffene Container, fuer die ein neueres Image bereitliegt: Die lassen sich sofort aktualisieren. Gestoppte gehen dabei
 * mit, allein wegen ihnen gibt es aber keinen Knopf.
 */
function updatableContainers(v: Vulnerability): VulnContainer[] {
  return countingContainers(v).some((c) => c.update) ? (v.containers ?? []).filter((c) => c.update) : [];
}

/** Laut Distribution nicht relevant: zählt nicht mit. Eine ältere geteilte Instanz zählt KEV trotzdem, dann gilt ihre Antwort. */
const notRelevant = (v: Vulnerability) => (v.state ? v.state === "NotRelevant" : v.unimportant && !v.isKev);

/** Gibt es etwas, das die Lücke schließen könnte? Systemupdate oder neueres Image; für Spalte, Filter und Kennzahl dieselbe Antwort. */
const hasUpdate = (v: Vulnerability) => !notRelevant(v) && (v.fixAvailable || countingContainers(v).some(hasNewImage));

/** Rot nur, wogegen es etwas gibt und was noch offen ist */
const kevColor = (v: Vulnerability) => (v.acknowledged || v.inactive ? "gray" : urgencyColor([{ state: v.state }]));

/** Wer betroffen ist: erst Hosts, dann Container als „Name @ Host" (ohne Dopplungen). */
function affectedNames(v: Vulnerability): string[] {
  const names = v.hosts.map((h) => h.hostName).concat(countingContainers(v).map((c) => `${c.name} @ ${c.hostName}`));
  return names.filter((n, i, a) => a.indexOf(n) === i);
}

/** Links zu den Quellen einer CVE. */
const sourceLinks = (cve: string, sources: string[]) => {
  const links: { label: string; href: string }[] = [{ label: "NVD", href: `https://nvd.nist.gov/vuln/detail/${cve}` }];
  if (sources.includes("OSV")) {
    links.push({ label: "OSV", href: `https://osv.dev/vulnerability/${cve}` });
    links.push({ label: "Debian", href: `https://security-tracker.debian.org/tracker/${cve}` });
    links.push({ label: "Ubuntu", href: `https://ubuntu.com/security/${cve}` });
  }
  if (sources.includes("MSRC")) links.push({ label: "MSRC", href: `https://msrc.microsoft.com/update-guide/vulnerability/${cve}` });
  if (sources.includes("KEV")) links.push({ label: "KEV", href: `https://www.cisa.gov/known-exploited-vulnerabilities-catalog?search_api_fulltext=${cve}` });
  if (sources.includes("EPSS")) links.push({ label: "EPSS", href: `https://api.first.org/data/v1/epss?cve=${cve}` });
  return links;
};


export function SecurityPage() {
  const { t } = useTranslation();
  const [items, setItems] = useState<Vulnerability[] | null>(null);
  const [fixFilter, setFixFilter] = useUrlValue<string>("fix", "all", ["all", "fix", "nofix"]);
  const [onlyKev, setOnlyKev] = useUrlFlag("kev");
  const [query, setQuery] = useUrlText("q");
  const [showAcked, setShowAcked] = useUrlFlag("acked");
  const [showUnimportant, setShowUnimportant] = useUrlFlag("unimportant");
  const [showInactive, setShowInactive] = useUrlFlag("stopped");
  const [ackFor, setAckFor] = useState<Vulnerability | null>(null);
  const [updating, setUpdating] = useState<string | null>(null);
  const { scoped, fresh } = useSiteScope();
  const can = useCan();
  const { isOn } = useFeatures();
  const navigate = useNavigate();

  // Alle betroffenen Container mit neuerem Image aktualisieren: je Host ein Job.
  const updateContainers = (v: Vulnerability) => {
    const targets = updatableContainers(v);
    const hosts = [...new Set(targets.map((c) => c.hostName))];
    const stacks = [...new Set(targets.map((c) => c.stack).filter((s): s is string => !!s))];
    confirmAction({
      title: t("security.containerFixTitle", { cve: v.cve }),
      message: (
        <Stack gap="xs">
          <Text size="sm">{t("security.containerFixText", { count: targets.length, hosts: hosts.join(", ") })}</Text>
          {stacks.length > 0 && <Text size="sm">{t("security.containerFixStacks", { count: stacks.length, names: stacks.join(", ") })}</Text>}
        </Stack>
      ),
      confirmLabel: t("security.containerFix"),
      onConfirm: async () => {
        setUpdating(v.cve);
        try {
          const path = `/api/vulnerabilities/${encodeURIComponent(v.cve)}/update-containers`;
          const result = await api.post<UpdateContainersResult>(scoped(path));
          const rolled = result.stacks ?? [];
          if (result.jobs.length + rolled.length === 0) {
            notifyError(new Error(result.skipped[0]?.reason ?? t("security.containerFixNone")));
          } else {
            notifySuccess(t("security.containerFixQueued", { count: result.jobs.length + rolled.length }));
            // Stack-Updates haben Verlauf und Protokoll unter Inventar → Stacks
            navigate(result.jobs.length === 0 ? "/inventory?tab=stacks" : result.jobs.length === 1 ? `/jobs/${result.jobs[0].jobId}` : "/auto-patch?tab=jobs&filter=active");
          }
        } catch (e) {
          notifyError(e);
        } finally {
          setUpdating(null);
        }
      },
    });
  };

  const load = useCallback((first = true) => {
    api.get<Vulnerability[]>(scoped("/api/vulnerabilities")).then(fresh(setItems)).catch(fresh(() => {
      if (first) setItems([]); // beim Nachladen den letzten Stand stehen lassen
    }));
  }, [scoped, fresh]);
  useReload(load, 60_000);

  const shown = useMemo(() => {
    const q = query.trim().toLowerCase();
    return (items ?? []).filter(
      (v) =>
        (showAcked || !v.acknowledged) &&
        (showUnimportant || !notRelevant(v) || v.isKev) &&
        (showInactive || !v.inactive) &&
        (!onlyKev || v.isKev) &&
        (fixFilter === "all" || (fixFilter === "fix" ? hasUpdate(v) : !hasUpdate(v))) &&
        (!q
          || v.cve.toLowerCase().includes(q)
          || v.hosts.some((h) => h.hostName.toLowerCase().includes(q) || (h.fix ?? h.package ?? "").toLowerCase().includes(q))
          || (v.containers ?? []).some((c) => c.name.toLowerCase().includes(q) || c.hostName.toLowerCase().includes(q) || (c.package ?? "").toLowerCase().includes(q))),
    );
  }, [items, fixFilter, onlyKev, query, showAcked, showUnimportant, showInactive]);

  // Kennzahlen ohne akzeptierte Lücken, ohne das, was laut Distribution nicht relevant ist (KEV steht trotzdem in der Liste und
  // wird neben der Kennzahl genannt), und ohne Lücken, die nur in gestoppten Containern stecken. Je Schalter die Zahl, die er
  // zusätzlich einblendet. KEV ist rot nur, wogegen es etwas gibt: dieselbe Einteilung wie auf Startseite und im Bericht.
  const notAcked = (items ?? []).filter((v) => !v.acknowledged);
  const ackedCount = (items ?? []).filter((v) => v.acknowledged && !v.inactive).length;
  const inactiveCount = notAcked.filter((v) => v.inactive && (!notRelevant(v) || v.isKev)).length;
  const unimportantCount = notAcked.filter((v) => !v.inactive && notRelevant(v) && !v.isKev).length;
  const all = notAcked.filter((v) => !v.inactive && !notRelevant(v));
  const kevNoFix = all.filter((v) => v.isKev && v.state === "NoFix").length;
  const kev = all.filter((v) => v.isKev).length - kevNoFix;
  const kevNotRelevant = notAcked.filter((v) => !v.inactive && v.isKev && notRelevant(v)).length;
  const high = all.filter((v) => (v.epss ?? 0) >= 0.1).length;
  const noFix = all.filter((v) => !hasUpdate(v)).length;

  return (
    <>
      <PageHeader title={t("nav.security")} description={t("security.pageDescription")} />
      <Stack gap="md">
        <SimpleGrid cols={{ base: 2, md: 4 }} spacing="md">
          <StatCard label={t("security.statTotal")} value={items ? all.length : "…"} icon={<IconShieldCheck size={20} />} color="violet" hint={t("security.statTotalHint")} />
          <StatCard label={t("overview.kev")} value={items ? kev : "…"} icon={<IconBug size={20} />} color="red" hint={<KevAside kev={{ kevNoFix, kevNotRelevant }} />} />
          <StatCard label={t("security.statHigh")} value={items ? high : "…"} icon={<IconFlame size={20} />} color="orange" hint={t("security.statHighHint")} />
          <StatCard label={t("security.statNoFix")} value={items ? noFix : "…"} icon={<IconShieldOff size={20} />} color="gray" hint={t("security.statNoFixHint")} />
        </SimpleGrid>

        <Card p={0}>
          <Group px="md" py="sm" gap="sm" wrap="wrap">
            <TextInput size="xs" placeholder={t("security.search")} leftSection={<IconSearch size={14} />} value={query} onChange={(e) => setQuery(e.currentTarget.value)} w={240} />
            <SegmentedControl
              size="xs"
              value={fixFilter}
              onChange={setFixFilter}
              data={[
                { value: "all", label: t("hostsPage.selAll") },
                { value: "fix", label: t("security.fixAvailable") },
                { value: "nofix", label: t("security.noFix") },
              ]}
            />
            <Switch size="xs" label={t("security.onlyKev")} checked={onlyKev} onChange={(e) => setOnlyKev(e.currentTarget.checked)} />
            {ackedCount > 0 && (
              <Switch size="xs" label={t("vulns.showAcked", { count: ackedCount })} checked={showAcked} onChange={(e) => setShowAcked(e.currentTarget.checked)} />
            )}
            {unimportantCount > 0 && (
              <Tooltip label={t("security.unimportantHint")} multiline w={320}>
                <Switch size="xs" label={t("security.showUnimportant", { count: unimportantCount })} checked={showUnimportant}
                  onChange={(e) => setShowUnimportant(e.currentTarget.checked)} />
              </Tooltip>
            )}
            {inactiveCount > 0 && (
              <Tooltip label={t("security.inactiveHint")} multiline w={320}>
                <Switch size="xs" label={t("security.showInactive", { count: inactiveCount })} checked={showInactive}
                  onChange={(e) => setShowInactive(e.currentTarget.checked)} />
              </Tooltip>
            )}
          </Group>
          {!items ? (
            <Loader m="md" />
          ) : shown.length === 0 ? (
            (items ?? []).length > 0 && all.length + kevNotRelevant > 0 ? (
              <EmptyState icon={<IconSearch size={28} />} title={t("hostsPage.noMatch")} text={t("hostsPage.noMatchText")} />
            ) : (
              <Text px="md" pb="md" c="dimmed" size="sm">{(items ?? []).length === 0 ? t("security.empty") : inactiveCount > 0 ? t("security.noneActive") : t("vulns.allAcked")}</Text>
            )
          ) : (
            <Table.ScrollContainer minWidth={960}>
              <Table>
                <Table.Thead>
                  <Table.Tr>
                    <Table.Th>CVE</Table.Th>
                    <Table.Th>{t("security.rating")}</Table.Th>
                    <Table.Th>{t("security.affected")}</Table.Th>
                    <Table.Th>{t("security.fix")}</Table.Th>
                    <Table.Th>{t("security.sources")}</Table.Th>
                    <Table.Th w={40} />
                  </Table.Tr>
                </Table.Thead>
                <Table.Tbody>
                  {shown.slice(0, 500).map((v) => (
                    <Table.Tr key={v.cve} style={v.acknowledged || v.inactive ? { opacity: 0.55 } : undefined}>
                      <Table.Td>
                        <Anchor component={Link} to={`/cves/${v.cve}`} ff="monospace" size="sm" fw={600}>
                          {v.cve}
                        </Anchor>
                        {v.kevName && <Text size="xs" c="dimmed" lineClamp={1} maw={320}>{v.kevName}</Text>}
                      </Table.Td>
                      <Table.Td>
                        <Group gap="xs" wrap="wrap">
                          {v.cvss !== null && (
                            <Tooltip label={t("security.cvssHint")}>
                              <Badge size="sm" color={cvssColor(v.cvss)}>CVSS {v.cvss.toFixed(1)}</Badge>
                            </Tooltip>
                          )}
                          {v.isKev && (
                            <Tooltip label={t("security.kevSince", { date: v.kevDateAdded ? formatDateTime(v.kevDateAdded).split(",")[0] : "?" })}>
                              <Badge size="sm" color={kevColor(v)} variant={kevColor(v) === "red" ? "filled" : undefined}>KEV</Badge>
                            </Tooltip>
                          )}
                          {v.kevRansomware && <Badge size="sm" color={kevColor(v)}>{t("security.ransomware")}</Badge>}
                          {v.unimportant && !v.state && (
                            <Tooltip label={t("security.unimportantHint")} multiline w={320}>
                              <Badge size="sm" color="gray" variant="outline">{t("security.unimportant")}</Badge>
                            </Tooltip>
                          )}
                          {v.epss !== null && (
                            <Tooltip label={t("security.epssHint", { percentile: Math.round((v.epssPercentile ?? 0) * 100) })}>
                              <Badge size="sm" color={epssColor(v.epss)}>EPSS {pct(v.epss)}</Badge>
                            </Tooltip>
                          )}
                        </Group>
                      </Table.Td>
                      <Table.Td>
                        {/* Hosts und Container zusammen: Eine Lücke kann allein im Image eines laufenden Containers stecken. */}
                        <HoverCard width={340} withinPortal openDelay={150}>
                          <HoverCard.Target>
                            <Text size="sm" style={{ cursor: "help" }}>
                              {affectedNames(v).slice(0, 3).join(", ")}
                              {affectedNames(v).length > 3 ? ` +${affectedNames(v).length - 3}` : ""}
                            </Text>
                          </HoverCard.Target>
                          <HoverCard.Dropdown>
                            <Stack gap={4}>
                              {v.hosts.map((h, i) => (
                                <Text key={i} size="xs">
                                  <Anchor component={Link} to={`/hosts/${h.hostId}`} size="xs">{h.hostName}</Anchor>
                                  {" · "}
                                  {h.fix ?? `${t(`vulns.state.${openStateKey(h.state, !!h.fixedIn)}`)}: ${h.package}`}
                                  {h.acknowledged && ` · ${t("vulns.acknowledged")}`}
                                </Text>
                              ))}
                              {(v.containers ?? []).map((c, i) => (
                                <Text key={`c${i}`} size="xs" c={isActive(c) ? undefined : "dimmed"}>
                                  <Anchor component={Link} to={`/hosts/${c.hostId}?tab=containers`} size="xs">{c.name}</Anchor>
                                  {` · ${t("security.inContainer", { host: c.hostName })} · `}
                                  {containerRemedy(c)}{!c.cleanup && !hasNewImage(c) && `: ${c.package}`}
                                  {!isActive(c) && ` · ${t("security.inactive")}`}
                                  {c.acknowledged && ` · ${t("vulns.acknowledged")}`}
                                </Text>
                              ))}
                            </Stack>
                          </HoverCard.Dropdown>
                        </HoverCard>
                      </Table.Td>
                      <Table.Td>
                        {/* Steckt die Luecke in Images, fuer die es ein neueres gibt, ist das die Behebung - mit Knopf. */}
                        {v.acknowledged ? (
                          <Badge size="sm" color="gray" variant="outline" leftSection={<IconEyeOff size={10} />}>{t("vulns.acknowledged")}</Badge>
                        ) : v.inactive ? (
                          <Tooltip label={t("security.inactiveHint")} multiline w={300}>
                            <Badge size="sm" color="gray" variant="outline">{t("security.inactive")}</Badge>
                          </Tooltip>
                        ) : v.state === "NotRelevant" ? (
                          <StateBadge state={v.state} hint={t("vulns.stateHint.NotRelevant")} />
                        ) : v.fixAvailable ? (
                          <Badge size="sm" color="teal">{t("security.fixAvailable")}</Badge>
                        ) : updatableContainers(v).length > 0 ? (
                          can.operate && isOn("AppUpdates") ? (
                            <Tooltip label={t("security.containerFixHint", { count: updatableContainers(v).length })} multiline w={300}>
                              <Button size="compact-xs" variant="light" color="blue" leftSection={<IconPackage size={12} />} loading={updating === v.cve}
                                onClick={() => updateContainers(v)}>
                                {t("security.containerFix")}
                              </Button>
                            </Tooltip>
                          ) : (
                            <Badge size="sm" color="blue">{t("security.containerFix")}</Badge>
                          )
                        ) : hasUpdate(v) ? (
                          <Tooltip label={t("cveLookup.containersBlocked")} multiline w={280}>
                            <Badge size="sm" color="gray">{containerRemedy(countingContainers(v).find(hasNewImage)!)}</Badge>
                          </Tooltip>
                        ) : (
                          <StateBadge state={v.state} published={v.state === "Fixable"}
                            hint={t(v.state === "Fixable" ? "security.publishedHint" : "security.noFixHint")} />
                        )}
                      </Table.Td>
                      <Table.Td>
                        <Group gap="xs" wrap="wrap">
                          {sourceLinks(v.cve, v.sources).map((l) => (
                            <Anchor key={l.label} href={l.href} target="_blank" rel="noreferrer" size="xs">{l.label}</Anchor>
                          ))}
                        </Group>
                      </Table.Td>
                      <Table.Td>
                        <Menu position="bottom-end" withinPortal>
                          <Menu.Target>
                            <ActionIcon color="gray" aria-label={t("vulns.actions")}><IconDots size={16} /></ActionIcon>
                          </Menu.Target>
                          <Menu.Dropdown>
                            {!v.fixAvailable && can.operate && (
                              <Menu.Item leftSection={<IconShieldSearch size={14} />} onClick={() => navigate(`/cves/${v.cve}?check=1`)}>{t("vulns.check")}</Menu.Item>
                            )}
                            {can.operate && !v.acknowledged && (
                              <Menu.Item leftSection={<IconEyeOff size={14} />} onClick={() => setAckFor(v)}>{t("vulns.ack")}…</Menu.Item>
                            )}
                            <Menu.Item leftSection={<IconEye size={14} />} component={Link} to={`/cves/${v.cve}`}>{t("vulns.details")}</Menu.Item>
                          </Menu.Dropdown>
                        </Menu>
                      </Table.Td>
                    </Table.Tr>
                  ))}
                </Table.Tbody>
              </Table>
            </Table.ScrollContainer>
          )}
        </Card>
        <Text size="xs" c="dimmed">{t("security.explain")}</Text>
      </Stack>
      {ackFor && <AckModal cve={ackFor.cve} hosts={ackFor.hosts} containers={ackFor.containers ?? []} opened onClose={() => setAckFor(null)} onDone={load} />}
    </>
  );
}
