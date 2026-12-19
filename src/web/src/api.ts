// Dünner Wrapper um fetch für die Dashboard-API.
import { currentLanguage, locale, t } from "./i18n";

export class ApiError extends Error {
  readonly status: number;
  readonly fieldErrors: Record<string, string[]>;

  constructor(status: number, message: string, fieldErrors: Record<string, string[]> = {}) {
    super(message);
    this.status = status;
    this.fieldErrors = fieldErrors;
  }
}

// Geteilte Site oben gewählt (Site-Sharing, „Weitere Seiten“): dieselben API-Adressen holt das Dashboard dann von der
// anderen Instanz (/api/remote-sites/{id}/mirror/api/…). Muss zur Liste in FederationProtocol.MatchMirror passen.
let mirrorBase: string | null = null;
const mirrorPatterns = [
  /^\/api\/(overview|hosts|jobs|utilization|vulnerabilities|software|monitoring|backups|compliance|compliance\/baselines|patch-freezes|package-holds|stacks|reports\/patch)$/,
  /^\/api\/hosts\/[0-9a-fA-F-]{36}(\/(software|metrics|monitoring|compliance|updates\/summary|updates\/changelog|containers\/[^/]+\/vulnerabilities))?$/,
  /^\/api\/jobs\/[0-9a-fA-F-]{36}(\/updates)?$/,
];

/** Von der Site-Auswahl gesetzt: Basis der gespiegelten API oder null (eigene Daten). */
export function setMirrorBase(base: string | null) {
  mirrorBase = base;
}

/** API-Pfad auf die gespiegelte API der geteilten Site umlenken, wenn sie gewählt ist und die Adresse geteilt wird. */
export function mirrored(path: string): string {
  if (!mirrorBase || path.startsWith("/api/remote-sites/")) return path;
  return mirrorPatterns.some((p) => p.test(path.split("?")[0])) ? mirrorBase + path : path;
}

async function request<T>(method: string, path: string, body?: unknown): Promise<T> {
  // Eine Datei (Blob) geht als Rohdaten durch, damit ein grosses Update-Paket nicht erst durch JSON muss.
  const raw = body instanceof Blob;
  const response = await fetch(method === "GET" ? mirrored(path) : path, {
    method,
    credentials: "same-origin",
    // Der Server liefert Fehlermeldungen in dieser Sprache.
    headers: {
      "Accept-Language": currentLanguage(),
      ...(body !== undefined && !raw ? { "Content-Type": "application/json" } : {}),
      ...(raw ? { "Content-Type": "application/octet-stream" } : {}),
    },
    body: raw ? (body as Blob) : body !== undefined ? JSON.stringify(body) : undefined,
  });

  if (!response.ok) {
    let message = t("common.errorStatus", { status: response.status });
    let fieldErrors: Record<string, string[]> = {};
    try {
      const problem = await response.json();
      fieldErrors = problem.errors ?? {};
      const firstFieldError = Object.values(fieldErrors)[0]?.[0];
      // ProblemDetails (detail/title) oder einfache Antworten wie { error: "…" }
      message = firstFieldError ?? problem.detail ?? problem.error ?? problem.title ?? message;
    } catch {
      if (response.status === 429) message = t("common.tooManyRequests");
    }
    throw new ApiError(response.status, message, fieldErrors);
  }

  // 204 und leere Antworten (z. B. 202 Accepted ohne Inhalt) haben keinen JSON-Body
  if (response.status === 204) return undefined as T;
  const text = await response.text();
  return (text ? JSON.parse(text) : undefined) as T;
}

export const api = {
  get: <T>(path: string) => request<T>("GET", path),
  post: <T>(path: string, body?: unknown) => request<T>("POST", path, body ?? {}),
  put: <T>(path: string, body: unknown) => request<T>("PUT", path, body),
  delete: <T>(path: string) => request<T>("DELETE", path),
  /** Datei als Rohdaten senden (Update-Paket). */
  upload: <T>(path: string, file: Blob) => request<T>("POST", path, file),
};

// --- Typen der Dashboard-API ---------------------------------------------------------------------

export interface SetupStatus {
  setupRequired: boolean;
}

export interface SetupStartResponse {
  totpSecret: string;
  otpAuthUri: string;
}

export type UserRole = "Admin" | "Operator" | "Viewer";
export type UserStatus = "Active" | "Invited" | "InviteExpired" | "Disabled";

export type UiMode = "Simple" | "Advanced";

export interface Me {
  id: string;
  username: string;
  role: UserRole;
  language: "de" | "en" | null;
  uiMode: UiMode;
}

export interface User {
  id: string;
  username: string;
  role: UserRole;
  status: UserStatus;
  createdAt: string;
  lastLoginAt: string | null;
  inviteExpiresAt: string | null;
  createdBy: string | null;
  /** Mit SSO-Konto verknüpft. ssoOnly: kein Passwort, nur SSO-Anmeldung. */
  sso: boolean;
  ssoOnly: boolean;
}

export interface InviteCreated {
  user: User;
  inviteUrl: string;
  expiresAt: string;
}

export interface InviteInfo {
  username: string;
  role: UserRole;
  expiresAt: string;
}

export type OsFamily = "Linux" | "Windows";
export type HostStatus = "Online" | "Offline" | "Pending" | "Revoked";

/** Lokale policy.json eines Hosts, wie der Agent sie meldet; null bei einem Wert = nicht gemeldet (Lite-Agent). */
export interface AgentPolicyReport {
  allowPatch: "All" | "Security" | "None";
  allowReboot: boolean | null;
  allowSelfUpdate: boolean | null;
  allowAppUpdates: boolean | null;
  trustServerUpdates: boolean | null;
  allowSystemChanges: boolean | null;
  allowSourceFixes: boolean | null;
  allowAutoUpdateChanges: boolean | null;
  allowMonitoringChanges: boolean | null;
  allowServerUpdate: boolean | null;
  allowUpdateRecipes: boolean | null;
  allowContainerManagement?: boolean | null;
  allowComposeEdit?: boolean | null;
  /** Windows: Pakete von Hand installieren und Komponentenspeicher reparieren */
  allowUpdateFixes?: boolean | null;
  /** Linux: Distributions-Upgrade auf das nächste Release ausführen lassen */
  allowReleaseUpgrade?: boolean | null;
  /** Basisordner für bearbeitbare Compose-Dateien und neue Stacks */
  composeRoot?: string | null;
  disabledModules: string[] | null;
}

/** Update-Stand eines Hosts. Gerechnet wird nur im Server (HostUpdates); ältere geteilte Instanzen schicken die optionalen Felder nicht mit. */
export interface UpdateCounts {
  lastScanAt: string | null;
  /** Systemupdates, die ein Patch-Job installiert (ohne zurückgehaltene) */
  pendingUpdates: number;
  /** davon Sicherheitsupdates */
  securityUpdates: number;
  /** davon Updates, die eine aktiv ausgenutzte Lücke schließen: Patchen hilft sofort */
  kevUpdates: number;
  /** offene, aktiv ausgenutzte Lücken wie auf der Sicherheitsseite, gegen die es etwas gibt (auch in Containern, ohne akzeptierte) */
  kevCves?: number | null;
  /** davon getrennt: noch ohne Fix */
  kevNoFix?: number | null;
  /** davon getrennt: laut Distribution nicht relevant; zählt nicht, wird aber genannt */
  kevNotRelevant?: number | null;
  containerUpdates?: number;
  programUpdates?: number;
  /** von Regeln zurückgehalten, in pendingUpdates nicht enthalten */
  heldUpdates?: number;
  heldSecurityUpdates?: number;
}

/** Offene KEV-Lücken, gegen die es etwas gibt: nur die sind rot. Ältere geteilte Instanzen kennen nur die Zahl der Updates dazu. */
export const openKev = (c: { kevUpdates: number; kevCves?: number | null }) => c.kevCves ?? c.kevUpdates;

/** Alles, was sich installieren lässt: System, Container und Programme. */
export const totalUpdates = (c: { pendingUpdates: number; containerUpdates?: number; programUpdates?: number }) =>
  c.pendingUpdates + (c.containerUpdates ?? 0) + (c.programUpdates ?? 0);

export interface HostSummary extends UpdateCounts {
  id: string;
  siteId: string;
  siteName: string;
  name: string;
  hostname: string;
  osFamily: OsFamily;
  osName: string | null;
  osVersion: string | null;
  agentVersion: string | null;
  /** Agent älter als der Server: wartet, läuft gerade, gescheitert oder nicht möglich (agentUpdateReason); Lite-Agents nicht */
  agentUpdate?: "outdated" | "updating" | "failed" | "unavailable" | null;
  /** Grund zu "unavailable", Texte wie auf der Host-Seite (hostDetail.agentReason_*) */
  agentUpdateReason?: AgentUpdateInfo["reason"];
  lastSeenAt: string | null;
  status: HostStatus;
  rebootRequired: boolean;
  nativeAutoUpdatesEnabled: boolean;
  autoPatch: AutoPatch;
  scheduledRunbook: string | null;
  /** kommagetrennt, z. B. "db,prod" */
  tags: string | null;
  containerUpdates: number;
  /** mit Proxmox-VM bzw. Hetzner-Server verknüpft */
  mapped: boolean;
  /** Worauf die Zuordnung zeigt (null = keine) */
  mapping?: HostMapping | null;
  /** lokale policy.json laut Agent (nur Anzeige); null = nicht gemeldet */
  policy?: AgentPolicyReport | null;
  /** aus allen Patch-Plänen genommen (auch Regeln und "alle übrigen" erfassen ihn nicht) */
  planExcluded?: boolean;
  /** Patch-Plan des Hosts (null = keiner, kein automatisches Patchen); scheduledRunbook = Name */
  planId: string | null;
  planGroup: string | null;
  planVia: PlanVia | null;
  /** Letzte Auslastung (null = keine Messung) */
  usage: { at: string; cpu: number; memory: number; disk: number | null } | null;
  /** Weg der letzten Agent-Anfrage: "direct" (intern) oder "public" (über den Reverse Proxy) */
  channel?: "direct" | "public" | null;
  /** Sicherheitsunterstützung des laufenden Releases; null = kein Datum bekannt (Windows, andere Distribution) */
  support?: Support | null;
}

export const splitTags = (tags: string | null | undefined) => (tags ? tags.split(",") : []);

export interface UpdateItem {
  name: string;
  currentVersion: string | null;
  availableVersion: string | null;
  isSecurity: boolean;
  classification: string | null;
  firstSeenAt: string;
  isHeld: boolean;
  /** kommagetrennt; null = noch nicht ermittelt */
  cves: string | null;
  isKev: boolean;
  maxEpss: number | null;
  /** höchster CVSS-Basiswert der zugeordneten CVEs (0–10); null = unbekannt */
  maxCvss: number | null;
  /** Wie oft dieses Update auf dem Host schon gescheitert ist (aus den letzten Patch-Jobs). */
  failedAttempts: number;
  /** Fehlercode des letzten Versuchs, z. B. "0x800F0991". */
  lastFailureCode: string | null;
  lastFailureAt: string | null;
}

/** App-eigener Update-Ablauf (Update-Rezept), vom Agent erkannt. */
export interface ContainerRecipe {
  id: string;
  /** Anzeige des Ablaufs, z. B. "mailcow update.sh" */
  name: string;
  /** Anwendung, z. B. "mailcow: dockerized" */
  app: string;
  docs: string | null;
  /** Hinweis für den Bestätigungsdialog (Sprache der Anfrage) */
  note: string | null;
  /** lokale Policy des Hosts erlaubt es (allowUpdateRecipes) */
  allowed: boolean;
  /** installierte Version, z. B. "2026-09" */
  installed?: string | null;
  /** neuere Version; null = aktuell oder nicht geprüft (dann ist checkedAt leer) */
  available?: string | null;
  checkedAt?: string | null;
  /** warum die letzte Prüfung auf eine neue Version scheiterte */
  checkError?: string | null;
}

export interface ContainerItem {
  name: string;
  image: string;
  state: string | null;
  /** zählt als Update: neues Image, das sich hier einspielen lässt (Regel im Server); Apps mit Update-Skript siehe recipe.available */
  updateAvailable: boolean;
  /** in der Registry liegt ein neues Image, auch wenn es sich hier nicht einspielen lässt (updateBlocker sagt, warum) */
  newImage?: boolean;
  /** Fall zum Aufräumen: Compose-Datei fehlt, Dienst steht nicht mehr darin, alter Stand eines abgebrochenen Updates */
  cleanup?: "noFile" | "noService" | "backup" | null;
  checkedAt: string | null;
  checkError: string | null;
  pinned: boolean;
  /** wann der Agent den Container zuletzt gemeldet hat */
  seenAt: string | null;
  /** "projekt/dienst", wenn per Docker Compose gestartet */
  compose: string | null;
  /** warum "Aktualisieren" nicht geht (Texte: containers.ts); null = geht */
  updateBlocker: string | null;
  exitCode: number | null;
  startedAt: string | null;
  finishedAt: string | null;
  /** Healthcheck: "healthy", "unhealthy", "starting"; null ohne */
  health: string | null;
  restartPolicy: string | null;
  /** Image aus keiner Registry (selbst gebaut) */
  localImage: boolean;
  /** selbst gebaut per Compose: Basis-Image; updateAvailable bezieht sich darauf */
  baseImage: string | null;
  vulns: ContainerVulns | null;
  /** Update-Rezept des Compose-Projekts (z. B. mailcow update.sh): ersetzt "Aktualisieren" */
  recipe?: ContainerRecipe | null;
  /** Compose-Dateien laut Labels, durch Komma getrennt */
  composeFiles?: string | null;
  /** sein Stack in einer verbundenen Portainer-Instanz: Darüber lässt er sich aktualisieren, aber nur der ganze Stack */
  portainer?: ContainerPortainer | null;
  /** der letzte Update-Job seines Stacks ist gescheitert (Job-Id) */
  failedUpdateJob?: string | null;
  /** vor dem Löschen geschützt, wodurch: ganzer Server, sein Stack oder er selbst; null = nicht */
  protected?: "host" | "stack" | "container" | null;
}

export interface ContainerPortainer {
  integrationId: string;
  stackId: number;
  stack: string;
  /** Name der Integration */
  portainer: string;
  git: boolean;
  gitRef: string | null;
  /** Container im ganzen Stack */
  containers: number;
  /** warum er sich nicht ausrollen lässt (Texte: containers.ts); null = geht */
  blocker: string | null;
}

/** Zeile aus "docker system df" (Bytes). */
export interface DockerDiskUsage {
  type: string;
  size: number;
  reclaimable: number;
  count: number;
}

/** Mini-Docker-Manager eines Hosts: null bei allowed/composeEdit = vom Agent nicht gemeldet. */
export interface ContainerManagement {
  agentSupports: boolean;
  allowed: boolean | null;
  composeEdit: boolean | null;
  composeRoot: string | null;
  disk: DockerDiskUsage[] | null;
  /** vor dem Löschen geschützt, auch Stacks, zu denen es gerade keinen Container gibt */
  protection?: ContainerProtection | null;
}

export interface ContainerProtection {
  host: boolean;
  stacks: string[];
  containers: string[];
}

/** Auftrag an docker.manage (siehe ContainerOps im Server). */
export interface ContainerManageRequest {
  op: "start" | "stop" | "restart" | "remove" | "down" | "prune" | "read" | "write" | "create" | "scan" | "clean";
  containers?: string[];
  project?: string;
  volumes?: boolean;
  content?: string;
  expectedSha256?: string;
  /** clean: Image-IDs aus dem Scan */
  images?: string[];
  /** clean: Volume-Namen aus dem Scan (Daten weg) */
  volumeNames?: string[];
  buildCache?: boolean;
  up?: boolean;
}

export interface ComposeFile {
  project: string;
  path: string;
  content: string;
  sha256: string;
}

/** Ungenutztes Image laut Scan (kein Container nutzt es, auch kein gestoppter). */
export interface UnusedImage {
  id: string;
  /** "repo:tag"; leer bei Images ohne Namen */
  references: string[];
  size: number;
  /** wie Docker es meldet, z. B. "2024-01-02 10:00:00 +0100 CET" */
  created: string | null;
}

export interface UnusedVolume {
  name: string;
  size: number | null;
  /** Compose-Projekt laut Label */
  project: string | null;
  driver: string | null;
}

/** Was "Platz freigeben" löschen könnte (je Eintrag auswählbar). */
export interface PruneScan {
  images: UnusedImage[];
  volumes: UnusedVolume[];
  buildCacheSize: number;
  buildCacheCount: number;
  volumeSizesKnown: boolean;
}

/** Lese-Job einer Compose-Datei: den Inhalt liefert der Server genau einmal. */
export interface ComposeRead {
  status: JobStatus;
  summary: string | null;
  file: ComposeFile | null;
  scan?: PruneScan | null;
  /** auf dem Host sind noch andere Jobs vorher dran */
  waits?: boolean;
}

/** Gespeicherter Stand einer Compose-Datei (öffnet den Editor sofort). */
export interface CachedCompose {
  file: ComposeFile;
  cachedAt: string | null;
  /** gleich dem Hash der letzten Container-Meldung */
  current: boolean;
  reportedAt: string;
}

/** Lücken im Image eines Containers (KEV oder EPSS ab 5 %), eingeteilt wie auf der Sicherheitsseite. Ältere geteilte Instanzen schicken die optionalen Felder nicht mit. */
export interface ContainerVulns {
  state: "ok" | "pending" | "unsupported" | "agent" | "off";
  /** offene, ohne akzeptierte und nicht relevante */
  count: number;
  /** davon aktiv ausgenutzt, mit neuerem Image */
  kev: number;
  /** davon aktiv ausgenutzt, noch ohne neueres Image */
  kevNoFix?: number;
  /** laut Debian nicht relevant, und wie viele davon aktiv ausgenutzt sind: zählen nicht, werden aber genannt */
  notRelevant?: number;
  kevNotRelevant?: number;
  accepted?: number;
  maxEpss: number | null;
  os: string | null;
  packages: number;
  scannedAt: string | null;
  error: string | null;
}

export interface ContainerVulnList {
  name: string;
  image: string;
  os: string | null;
  packages: number;
  scannedAt: string | null;
  items: {
    cve: string;
    /** Quellpaket, wie OSV es kennt */
    package: string;
    /** was davon im Image steckt (z. B. "apache2-utils"); null = heisst genauso */
    installed: string | null;
    installedVersion: string | null;
    isKev: boolean;
    kevName: string | null;
    epss: number | null;
    epssPercentile: number | null;
    /** Debian stuft die Luecke fuer dieses Paket als unwichtig ein */
    unimportant: boolean;
    state?: "Fixable" | "NoFix" | "NotRelevant";
    acknowledged?: boolean;
  }[];
}

export interface AddressItem {
  address: string;
  prefixLength: number | null;
  interfaceName: string | null;
  subnetName: string | null;
}

export interface HostDetail {
  summary: HostSummary;
  kernelVersion: string | null;
  uptime: string | null;
  enrolledAt: string;
  certificateExpiresAt: string;
  updates: UpdateItem[];
  addresses: AddressItem[];
  integrationId: string | null;
  integrationName: string | null;
  externalId: string | null;
  /** Zuordnung von Hand gesetzt oder gelöst (Auto-map fasst sie nicht an). */
  mappingManual?: boolean;
  /** Mini-Docker-Manager: was Agent und lokale Policy erlauben, dazu "docker system df" */
  containerManagement?: ContainerManagement | null;
  containers: ContainerItem[];
  agentUpdate: AgentUpdateInfo | null;
  /** 1 = alter Check-in (Push), 2 = Pull-Agent, 0 = noch nie gemeldet. */
  agentProtocol: number;
  modules: HostModule[] | null;
  /** Paketquellen, die beim letzten Scan nicht ladbar waren (apt). */
  brokenSources: BrokenSource[] | null;
  /** Schalter "Kaputte Paketquellen deaktivieren" an */
  autoFixSources: boolean;
  /** Vergleich laufender Dienste/Container vor und nach dem letzten Neustart (null = keiner, ausgeblendet oder Schalter aus) */
  rebootCheck: RebootCheck | null;
  /** Update-Scan alle n Stunden statt des Standards (null = Standard) */
  updateScanHours: number | null;
  /** Registry-Abfrage für die Images dieses Hosts alle n Stunden (null = Standard) */
  imageCheckHours: number | null;
  /** letzter erfolgreicher Update-Scan */
  lastScanAt: string | null;
  /** Bereitschaft für das nächste Distro-Release (null = noch nicht geprüft, kein apt-System oder Schalter aus) */
  release: ReleaseReadiness | null;
  /** Container-Pläne und reaktive Pläne, die den Host erfassen */
  otherPlans?: HostPlan[] | null;
}

export type ReadinessSeverity = "Blocker" | "Warning" | "Info";

/** Ein Befund des Upgrade-Checks. Titel kommt per i18n aus `code`, `detail` ist der Text des Agents (englisch). */
export interface ReadinessFinding {
  code: string;
  severity: ReadinessSeverity;
  detail: string | null;
}

/** Weg zum nächsten Release: Ubuntu-Werkzeug, apt (Debian), Proxmox bzw. Windows Update (beide eigener Pfad) oder keiner bekannt. */
export type ReleaseMethod = "do-release-upgrade" | "apt" | "proxmox" | "windows" | "none";

/** Ergebnis von release.check: nur gelesen, AIOPatcher upgradet selbst nichts. */
export interface ReleaseReadiness {
  distroId: string | null;
  codename: string | null;
  versionId: string | null;
  /** Nächstes Release, wie der Host es nennt; null = keines verfügbar. */
  targetName: string | null;
  method: ReleaseMethod;
  upgradeAvailable: boolean;
  findings: ReadinessFinding[];
  checkedAtUtc: string;
  /** Ziel ist Debian testing bzw. die Ubuntu-Entwicklungsversion (nur im Kanal "prerelease"). */
  targetIsPrerelease?: boolean;
}

/**
 * Phase der Sicherheitsunterstützung eines Releases: läuft noch, endet bald (ein halbes Jahr), wird nur noch von
 * Debian LTS getragen, oder ist vorbei.
 */
export type SupportState = "Supported" | "EndingSoon" | "Extended" | "Ended";

/** Wie lange bekommt das laufende Release noch Sicherheitsupdates? Fehlt ganz, wenn kein Datum bekannt ist. */
export interface Support {
  state: SupportState;
  /** Erkanntes Release, z. B. "Debian 12 (bookworm)" */
  release: string;
  /** Letzter Tag mit Sicherheitsupdates ohne weiteres Zutun ("JJJJ-MM-TT") */
  end: string;
  /** Tage bis end; negativ = so lange schon vorbei */
  days: number;
  /** Ende der regulären Unterstützung (bei Debian liegt danach noch LTS) */
  securityEnd: string | null;
  /** Ende der Verlängerung; null = keine bekannt */
  extendedEnd: string | null;
  /** Name der Verlängerung ("Debian LTS", "Ubuntu Pro (ESM)"); null = keine bekannt */
  extension: string | null;
  /** Die Verlängerung muss jemand anmelden und bezahlen: sie trägt nicht von allein */
  extensionIsPaid: boolean;
}

/**
 * Warum eine Schnellaktion im OS-Inventar nicht geht; null = sie geht. Die ersten drei gelten für Snapshot und
 * Backup, die übrigen nur für das Release-Upgrade.
 */
export type QuickActionReason =
  | "featureOff" | "noMapping" | "unsupported"
  | "snapshotOff" | "agent" | "policy" | "notReady" | "blockers" | "method" | "busy";

/** Schnellaktion je Host (Snapshot, Backup prüfen): geht sie, und wenn nicht, warum nicht. */
export interface QuickAction {
  available: boolean;
  reason: QuickActionReason | null;
  /** Name der Verbindung (Proxmox VE, Hetzner Cloud) */
  integration: string | null;
  /** Zugeordnete VM bzw. Server ("pve/qemu/131") */
  machine: string | null;
}

/** Eine Zeile in Inventar → OS-Inventar: Betriebssystem, Kernel und letzter Stand der Release-Prüfung. */
export interface OsInventoryRow {
  hostId: string;
  host: string;
  site: string;
  osFamily: OsFamily;
  os: string;
  osVersion: string | null;
  kernel: string | null;
  status: HostStatus;
  codename: string | null;
  versionId: string | null;
  targetName: string | null;
  method: ReleaseMethod;
  upgradeAvailable: boolean;
  blockers: number;
  warnings: number;
  checkedAt: string | null;
  targetIsPrerelease: boolean;
  /** Agent dieses Hosts kann die Release-Prüfung (Linux, Modul gemeldet und nicht abgeschaltet). */
  canCheck: boolean;
  findings: ReadinessFinding[];
  snapshot: QuickAction;
  backup: QuickAction;
  /** Release-Upgrade ausführen: nur mit Schalter, Freigabe des Hosts, ohne Blocker und mit Snapshot-Weg. */
  upgrade: QuickAction;
  /** Probelauf anfordern: nur Debian, Agent muss es können – ändert nichts, braucht also keine Freigabe. */
  previewAction: QuickAction;
  /** Ergebnis des letzten Probelaufs; null = noch keiner gelaufen. */
  preview: ReleasePreview | null;
  /** Sicherheitsunterstützung des laufenden Releases; null = kein Datum bekannt (andere Distribution, Proxmox). */
  support: Support | null;
}

/** Eine Paketquelle im Probelauf: Welche Suite bräuchte sie, und bietet die Adresse das neue Release schon an? */
export interface ReleasePreviewSource {
  source: string;
  file: string | null;
  targetSuite: string;
  /** null = nicht geprüft (keine HTTP-Adresse, Netz weg) */
  available: boolean | null;
  /** Quelle der Distribution: die stellt der Upgrade selbst um */
  own: boolean;
}

/**
 * Probelauf des Release-Upgrades (nur Debian): was das Upgrade täte, gerechnet mit den Quellen des nächsten
 * Releases. Der Host bleibt dabei unberührt.
 */
export interface ReleasePreview {
  checkedAt: string;
  targetName: string | null;
  /** Der Probelauf ist durchgelaufen; sonst sagt problem, warum nicht. */
  ran: boolean;
  problem: string | null;
  upgraded: number;
  installed: number;
  removed: number;
  /** Pakete, die apt zurückhalten würde; -1 = nicht ermittelt */
  keptBack: number;
  downloadBytes: number;
  /** Zusätzlicher Platzbedarf; negativ = es würde Platz frei */
  diskBytes: number;
  removedPackages: string[];
  /** Fremdquellen, die auf dem alten Release stehen bleiben und den Upgrade aufhalten */
  blocking: ReleasePreviewSource[];
  /** Davon die, deren Adresse das neue Release schon anbietet */
  blockingReady: number;
  problems: string[];
}

/** Ein Snapshot der Maschine eines Hosts (Proxmox VE, Hetzner Cloud). */
export interface SnapshotRow {
  /** Womit der Snapshot angesprochen wird (Proxmox: snapname, Hetzner: Name aus der Beschreibung oder Image-ID) */
  name: string;
  createdAt: string | null;
  description: string | null;
  sizeBytes: number | null;
  /** Von AIOPatcher angelegt (Name beginnt mit aiop_) */
  byAioPatcher: boolean;
}

export interface SnapshotList {
  host: string;
  integration: string | null;
  machine: string | null;
  /** Schalter „Auf Snapshot zurückrollen“ an; zusätzlich braucht es einen Admin. */
  canRollback: boolean;
  /** Zurückrollen setzt die Maschine aus dem Image neu auf (Hetzner Cloud). */
  rebuild: boolean;
  snapshots: SnapshotRow[];
}

/** Antwort auf „Zurückrollen“: started = die Maschine läuft danach wieder. */
export interface RollbackStarted {
  name: string;
  started: boolean;
}

/**
 * Zustand eines Hosts in der Upgrade-Schlange: wartet, Snapshot läuft, Upgrade läuft, durch, gescheitert,
 * übersprungen (nichts zu tun oder nicht erlaubt), abgebrochen, oder der Zeitraum war vorbei.
 */
export type UpgradeQueueStatus =
  "Waiting" | "Snapshotting" | "Running" | "Succeeded" | "Failed" | "Skipped" | "Cancelled" | "Expired";

/** Ein Host in der Upgrade-Schlange. Abgearbeitet wird sie vom Server, einer nach dem anderen. */
export interface UpgradeQueueRow {
  id: number;
  /** Zusammen eingestellte Hosts; scheitert einer, bleibt der Rest des Stapels stehen. */
  batchId: string;
  hostId: string | null;
  host: string;
  target: string;
  status: UpgradeQueueStatus;
  message: string | null;
  snapshot: string | null;
  jobId: string | null;
  /** Frühester Start; null = sobald die Reihe frei ist. */
  startAfter: string | null;
  /** Danach wird kein Host mehr begonnen; null = ohne Ende. */
  notAfter: string | null;
  createdAt: string;
  finishedAt: string | null;
  /** Wartet noch, lässt sich also aus der Schlange nehmen. */
  canCancel: boolean;
}

/** Antwort auf „in die Schlange stellen“: wie viele drin sind, und wer warum nicht. */
export interface QueuedUpgrades {
  batchId: string;
  queued: number;
  skipped: { hostId: string; host: string; reason: string }[];
}

export interface OsInventory {
  generatedAt: string;
  siteId: string | null;
  siteName: string | null;
  /** Schalter „Upgrade-Bereitschaft“ an; sonst bleiben die Release-Spalten leer. */
  releaseChecks: boolean;
  channel: ReleaseChannel;
  summary: {
    hosts: number; linux: number; checked: number; unchecked: number; upgradeAvailable: number; ready: number; blocked: number;
    /** Hosts auf einem Release ohne Sicherheitsunterstützung */
    unsupported: number;
    /** Hosts, deren Unterstützung in weniger als einem halben Jahr endet */
    supportEnding: number;
    /** Hosts mit einem Release-Pfad (Linux und Windows, deren Agent die Prüfung kann) */
    checkable: number;
  };
  hosts: OsInventoryRow[];
  /** Upgrade-Schlange: was läuft, was wartet, und die Stapel der letzten Tage */
  queue: UpgradeQueueRow[];
}

export type AiProvider = "anthropic" | "openai" | "compatible";

/** Einstellungen → KI (Zusammenfassungen der Patchnotes); der API-Schlüssel selbst kommt nie zurück. */
export interface AiSettings {
  enabled: boolean;
  provider: AiProvider;
  model: string;
  defaultModel: string;
  baseUrl: string | null;
  hasApiKey: boolean;
  language: "de" | "en";
  updatedBy: string | null;
  updatedAt: string | null;
  /** Verbrauch der letzten Tage laut Anbieter */
  usage: { days: number; requests: number; inputTokens: number; outputTokens: number };
  /** Ratenlimits des Schlüssels aus der letzten Antwort (null: noch keine Anfrage oder Anbieter meldet keine) */
  limits: AiRateLimits | null;
  /** Ratenlimit erreicht: Zusammenfassungen pausieren bis dahin */
  pausedUntil: string | null;
}

export interface AiLimit {
  limit: number;
  remaining: number;
  resetAt: string | null;
}

export interface AiRateLimits {
  provider: AiProvider;
  observedAt: string;
  requests: AiLimit | null;
  tokens: AiLimit | null;
  inputTokens: AiLimit | null;
  outputTokens: AiLimit | null;
}

/** Eine Anfrage an die KI (Protokoll unter Einstellungen → KI) */
export interface AiRequest {
  id: number;
  at: string;
  kind: "packages" | "host" | "test";
  model: string;
  hostId: string | null;
  hostName: string | null;
  items: number;
  inputTokens: number;
  outputTokens: number;
  durationMs: number;
  outcome: "ok" | "error" | "rateLimited";
  error: string | null;
}

/** "Was bringen diese Updates?" eines Hosts */
export interface HostUpdateSummary {
  state: "ready" | "pending" | "error" | "off" | "none";
  text: string | null;
  error: string | null;
  model: string | null;
  updateCount: number;
  createdAt: string | null;
}

/** Ein Update in einem Patch-Job (beim Start festgehalten) */
export interface JobUpdate {
  name: string;
  from: string | null;
  to: string | null;
  security: boolean;
  state: "planned" | "installed" | "notInstalled" | "failed" | "unknown";
  hasChangelog: boolean;
  summary: string | null;
  /** Nur bei "failed": KB-Nummer bzw. Paketname für die Links (Update-Katalog, KB-Artikel). */
  package: string | null;
  /** Nur bei "failed": Fehlercode des Systems, z. B. "0x800F0991". */
  code: string | null;
  /** Nur bei "failed": Klartext des Agents (englisch), falls das Dashboard den Code nicht kennt. */
  reason: string | null;
}

/** Release-Kanal des Distro-Upgrade-Checks: nur stabile Releases (Standard) oder auch Vorabversionen. */
export type ReleaseChannel = "stable" | "prerelease";

/** Einstellungen → Scan-Intervalle (Standard für alle Hosts). */
export interface ScanSettings {
  updateScanHours: number;
  imageCheckHours: number;
  allowedHours: number[];
  /** neue Agent-Version höchstens alle n Minuten anbieten */
  agentUpdateMinutes: number;
  allowedAgentMinutes: number[];
  updatedBy: string | null;
  updatedAt: string | null;
  /** weitere Intervalle (Auslastung, Systemdaten, Integrationen, Versionsprüfung …) */
  timings: TimingSetting[] | null;
  releaseChannel: ReleaseChannel;
  /** geplante Jobs abbrechen, wenn der Host sie nicht in n Stunden abholt (0 = nie) */
  jobExpiryHours: number;
  allowedJobExpiryHours: number[] | null;
}

export interface TimingSetting {
  key: "metrics" | "system" | "containers" | "inventory" | "monitoring" | "backups" | "opnsense" | "sharing" | "releaseCheck";
  minutes: number;
  defaultMinutes: number;
  allowed: number[];
}

/** reason: stopped = Dienst gestoppt/fehlgeschlagen, noRestart = Container ohne Restart-Policy, null = läuft einfach nicht */
export interface RebootCheckItem {
  kind: "service" | "container";
  name: string;
  reason: "stopped" | "noRestart" | null;
}

export interface RebootCheck {
  bootedAt: string;
  baselineAt: string;
  checkedAt: string;
  servicesBefore: number;
  containersBefore: number;
  missing: RebootCheckItem[];
  recovered: RebootCheckItem[];
}

export interface BrokenSource {
  source: string;
  reason: string;
  permanent: boolean;
  file: string | null;
  fixable: boolean;
}

export interface HostModule {
  id: string;
  available: boolean;
  disabledLocally: boolean;
  disabledInDashboard: boolean;
  required: boolean;
  actions: string[];
}

export type AgentUpdateOutcome = "Installed" | "RolledBack" | "Rejected";

/** available: Server hat eine neuere Agent-Version. blocked: diese ist hier gescheitert und wird nicht erneut angeboten. */
export interface AgentUpdateInfo {
  latestVersion: string;
  available: boolean;
  blocked: boolean;
  lastOutcome: AgentUpdateOutcome | null;
  fromVersion: string | null;
  toVersion: string | null;
  message: string | null;
  at: string | null;
  /** Stand des Self-Updates; reason nur bei "unavailable" */
  state: "current" | "waiting" | "updating" | "failed" | "unavailable";
  reason: "unknown" | "lite" | "featureOff" | "noBuild" | "unsigned" | "agentNoUpdate" | null;
  /** frühestens dann bietet der Server das Update wieder an (null = beim nächsten Abruf) */
  nextOfferAt: string | null;
}

export interface Overview {
  sites: number;
  hosts: number;
  online: number;
  offline: number;
  pendingUpdates: number;
  securityUpdates: number;
  hostsWithSecurityUpdates: number;
  rebootRequired: number;
  nativeAutoUpdateConflicts: number;
  autoPatchHosts: number;
  runningJobs: number;
  activeFreeze: { id: string; name: string; siteId: string | null; endsAt: string } | null;
  kevHosts: number;
  kevUpdates: number;
  /** verschiedene offene KEV-Lücken, dieselben Zahlen wie auf der Sicherheitsseite: mit Fix, ohne Fix, nicht relevant */
  kevCves?: number;
  kevNoFix?: number;
  kevNoFixHosts?: number;
  kevNotRelevant?: number;
  containerUpdates: number;
  programUpdates?: number;
  heldUpdates?: number;
  /** Hosts, die in keinem Patch-Plan sind (werden nicht automatisch gepatcht) */
  hostsWithoutPlan: number;
  /** Läufe, die auf einen Menschen warten: Freigabe vor einer Gruppe oder nach einem Fehler angehalten. */
  attention: RunAttention | null;
  /** Jobs, die zuletzt gescheitert sind (ohne "mit Fehlern erledigt"); null = keine. */
  failedJobs: FailedJobs | null;
  /** OPNsense-Firewalls mit offenem Firmware-Update */
  firmware?: FirmwareUpdate[] | null;
}

export interface FirmwareUpdate {
  id: string;
  name: string;
  current: string | null;
  latest: string | null;
  packages: number;
}

export interface FailedJobs {
  count: number;
  /** Zeitraum in Tagen, den die Zahl abdeckt. */
  days: number;
  /** Nur bei genau einem: der Job selbst. */
  jobId: string | null;
  hostName: string | null;
}

export interface RunAttention {
  waitingApproval: number;
  paused: number;
  /** Ältester dieser Läufe (Freigaben zuerst), für Verweis und Knopf. */
  runId: string | null;
  planName: string | null;
  waveName: string | null;
}

export interface EnrollmentTokenCreated {
  id: string;
  token: string;
  expiresAt: string;
  serverUrl: string;
  caFingerprintSha256: string;
  windowsInstallScriptSha256: string | null;
  /** öffentliche Adresse über den Reverse Proxy (Einstellungen → Öffentlicher Zugang), null = nicht eingerichtet */
  publicUrl: string | null;
  linuxInstallScriptSha256: string | null;
  /** "linux-x64=HASH,..." für den Download über die öffentliche Adresse */
  agentSha256: string | null;
}

/** Hat sich mit diesem Token schon ein Host gemeldet? ("Host hinzufügen" sieht in Ruhe nach.) */
export interface EnrollmentState {
  hostId: string | null;
  hostName: string | null;
  /** Der Agent hat sich nach der Anmeldung auch gemeldet. */
  reported: boolean;
  expired: boolean;
}

/** Treffer der Update-Suche in der Befehlspalette: dieser Host hat dieses Update offen. */
export interface UpdateSearchHit {
  hostId: string;
  hostName: string;
  siteName: string;
  name: string;
  version: string | null;
  isSecurity: boolean;
  firstSeenAt: string;
}

export interface EnrollmentToken {
  id: string;
  siteId: string;
  label: string | null;
  createdAt: string;
  expiresAt: string;
}

export type JobType =
  | "Scan" | "Patch" | "Reboot" | "AppUpdate" | "SystemChange" | "ContainerUpdate" | "ServerUpdate" | "ContainerManage"
  | "UpdatePackage" | "UpdateRepair" | "ReleaseUpgrade" | "Cleanup";
export type PatchScope = "Security" | "All";
/** SucceededWithErrors: Patch-Job, bei dem einzelne Updates gescheitert sind (Gruende am Job). */
export type JobStatus = "Queued" | "Running" | "Succeeded" | "SucceededWithErrors" | "Failed" | "Rejected" | "Cancelled";

export interface Job {
  id: string;
  hostId: string;
  hostName: string;
  siteName: string;
  type: JobType;
  scope: PatchScope;
  allowReboot: boolean;
  status: JobStatus;
  requestedBy: string;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  summary: string | null;
  rebootPerformed: boolean;
  notAfter: string | null;
  /** gescheiterter Job abgehakt: mahnt auf der Startseite nicht mehr */
  acknowledgedAt?: string | null;
  acknowledgedBy?: string | null;
  /** Nur apt: nach den Updates alte Kernel entfernen (fuer "erneut ausfuehren"). */
  removeOldKernels: boolean;
  /** Wartender Job: wie viele auf dem Host vorher dran sind, der laufende eingeschlossen (fehlt bei geteilten Sites) */
  ahead?: number;
}

export interface JobLogLine {
  id: number;
  timestamp: string;
  text: string;
}

export interface JobDetail {
  job: Job;
  lines: JobLogLine[];
  /** Wartender Job: was auf dem Host vorher dran ist, in der Reihenfolge */
  ahead?: Job[];
}

export const isActiveJob = (status: JobStatus) => status === "Queued" || status === "Running";

export function describeJob(job: Pick<Job, "type" | "scope" | "allowReboot">): string {
  switch (job.type) {
    case "Scan":
      return t("jobType.scan");
    case "Reboot":
      return t("jobType.reboot");
    case "AppUpdate":
      return t("jobType.appUpdate");
    case "SystemChange":
      return t("jobType.systemChange");
    case "ContainerUpdate":
      return t("jobType.containerUpdate");
    case "ContainerManage":
      return t("jobType.containerManage");
    case "ServerUpdate":
      return t("jobType.serverUpdate");
    case "UpdatePackage":
      return t("jobType.updatePackage");
    case "UpdateRepair":
      return t("jobType.updateRepair");
    case "ReleaseUpgrade":
      return t("jobType.releaseUpgrade");
    case "Cleanup":
      return t("jobType.cleanup");
    case "Patch":
      return `${job.scope === "Security" ? t("jobType.security") : t("jobType.all")}${job.allowReboot ? t("jobType.plusReboot") : ""}`;
  }
}

// --- Formatierung --------------------------------------------------------------------------------

export function formatRelative(iso: string | null): string {
  if (!iso) return t("common.never");
  const seconds = Math.round((Date.now() - new Date(iso).getTime()) / 1000);
  if (seconds < 60) return t("relative.justNow");
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return t("relative.minutes", { count: minutes });
  const hours = Math.round(minutes / 60);
  if (hours < 48) return t("relative.hours", { count: hours });
  return t("relative.days", { count: Math.round(hours / 24) });
}

export function formatDateTime(iso: string | null): string {
  return iso ? new Date(iso).toLocaleString(locale()) : "–";
}

/** Date → Wert für ein <input type="datetime-local"> (Ortszeit des Browsers, ohne Zeitzone). */
export const toLocalInput = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16);

/** Wert eines <input type="datetime-local"> → ISO mit Zeitzone, wie der Server es erwartet. */
export const fromLocalInput = (value: string) => new Date(value).toISOString();

/**
 * Reines Datum ("JJJJ-MM-TT") ohne Uhrzeit und ohne Zeitzone: selbst zusammengesetzt, weil new Date("2026-08-31")
 * UTC-Mitternacht meint und westlich von Greenwich den Vortag anzeigen würde.
 */
export function formatDay(day: string | null): string {
  const match = /^(\d{4})-(\d{2})-(\d{2})/.exec(day ?? "");
  return match ? new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3])).toLocaleDateString(locale()) : "–";
}

/** .NET TimeSpan ("d.hh:mm:ss.fffffff" bzw. "hh:mm:ss") → "3 T 4 Std." */
export function formatUptime(value: string | null): string {
  if (!value) return "–";
  const match = /^(?:(\d+)\.)?(\d+):(\d+):(\d+)/.exec(value);
  if (!match) return value;
  const days = Number(match[1] ?? 0);
  const hours = Number(match[2]);
  return days > 0 ? t("format.uptimeDays", { days, hours }) : t("format.uptimeHours", { hours, minutes: Number(match[3]) });
}

export interface Site {
  id: string;
  name: string;
  description: string | null;
  allowedAgentCidrs: string | null;
  hostCount: number;
  createdAt: string;
}

// --- Auto-Patch ----------------------------------------------------------------------------------

export interface AutoPatch {
  enabled: boolean;
  scope: PatchScope;
  allowReboot: boolean;
  /** Bitmaske: Mo=1, Di=2, Mi=4, Do=8, Fr=16, Sa=32, So=64 */
  days: number;
  /** "HH:mm:ss" in der Zeitzone des Servers */
  start: string;
  durationMinutes: number;
  nextWindowStart: string | null;
  nextWindowEnd: string | null;
  lastWindowStart: string | null;
  lastWindowNote: string | null;
  windowOpenNow: boolean;
}

export interface ServerInfo {
  version: string;
  timeZone: string;
  nowUtc: string;
  latestVersion: string | null;
  releaseUrl: string | null;
  updateAvailable: boolean;
  /** Hosts, deren Agent den Server aktualisieren kann (Setup mit aiopatcher-update) */
  updateHosts: { id: string; name: string }[] | null;
  runningUpdateJob: string | null;
  /** Repository auf GitHub, für den Link an der Versionsanzeige (Patchnotes); null = keines eingetragen */
  repositoryUrl: string | null;
}

const weekdayKeys = ["mon", "tue", "wed", "thu", "fri", "sat", "sun"] as const;

/** Wochentage als Bitmaske, beginnend mit Montag. `short` ist ein Getter, damit die Sprache beim Rendern gilt. */
export const weekdays: { bit: number; readonly short: string }[] = weekdayKeys.map((key, i) => ({
  bit: 1 << i,
  get short() {
    return t(`weekdays.${key}`);
  },
}));

/** "Mo–Fr 03:00" bzw. "täglich 03:00" bzw. "Di, Do 22:30" */
export function describeWindow(a: Pick<AutoPatch, "days" | "start" | "durationMinutes">): string {
  const time = a.start.slice(0, 5);
  const hours = a.durationMinutes % 60 === 0 ? t("format.hours", { count: a.durationMinutes / 60 }) : t("format.minutes", { count: a.durationMinutes });
  let days: string;
  if (a.days === 127) days = t("window.daily");
  else if (a.days === 31) days = t("window.weekdays");
  else if (a.days === 96) days = t("window.weekend");
  else days = weekdays.filter((d) => (a.days & d.bit) !== 0).map((d) => d.short).join(", ") || t("window.noDays");
  return `${days} ${time} (${hours})`;
}

export function formatWindowStart(iso: string | null): string {
  if (!iso) return "–";
  return new Date(iso).toLocaleString(locale(), { weekday: "short", day: "2-digit", month: "2-digit", hour: "2-digit", minute: "2-digit" });
}

// --- Mehrfachauswahl ------------------------------------------------------------------------------

export interface BulkSkip {
  hostId: string;
  hostName: string;
  reason: string;
}

export interface BulkJobResult {
  created: number;
  skipped: BulkSkip[];
}

export interface BulkAutoPatchResult {
  updated: number;
  skipped: BulkSkip[];
}

// --- Abläufe -------------------------------------------------------------------------------------

export type FailurePolicy = "ContinueAndReport" | "FinishWaveThenPause" | "StopImmediately";
export const failurePolicies: FailurePolicy[] = ["ContinueAndReport", "FinishWaveThenPause", "StopImmediately"];
export type RunStatus = "Running" | "WaitingApproval" | "Paused" | "Succeeded" | "Failed" | "Cancelled";
export type RunItemStatus = "Pending" | "Preparing" | "Running" | "Verifying" | "Succeeded" | "Failed" | "Skipped";

/** Was ein Plan aktualisiert: das Betriebssystem oder Docker-Container */
export type PlanTarget = "System" | "Containers";

export type PlanTriggerKind =
  | "Kev" | "Ransomware" | "Cvss" | "Epss" | "SecurityUpdate" | "Package" | "SecurityCount" | "UpdateAge" | "RebootRequired" | "MissedWindow"
  | "NewImage" | "ContainerUnhealthy" | "AppVersion";

/** Auslöser eines reaktiven Plans; mehrere sind mit ODER verknüpft */
export interface PlanTrigger {
  kind: PlanTriggerKind;
  /** Schwelle (CVSS, EPSS in Prozent, Anzahl, Tage) */
  value?: number | null;
  /** Paketmuster, kommagetrennt */
  pattern?: string | null;
}

/** Reaktiver Plan: startet bei Ereignissen, nur für die betroffenen Hosts */
export interface PlanReaction {
  /** scharf; aus = startet nur von Hand */
  enabled: boolean;
  triggers: PlanTrigger[];
  delayHours: number;
  cooldownHours: number;
  ignoreFreezes: boolean;
  /** Hosts mit Ereignissen, für die noch kein Lauf gestartet ist (warum: schedule.lastWindowNote) */
  waitingHosts: number;
  waitingReason: string | null;
}

/** Was die Auslöser eines (ungespeicherten) Plans jetzt schon treffen */
export interface TriggerPreview {
  hosts: { id: string; name: string; details: string[] }[];
}

/** Weiterer Plan eines Hosts neben dem normalen Patch-Plan */
export interface HostPlan {
  id: string;
  name: string;
  target: PlanTarget;
  reactive: boolean;
  enabled: boolean;
  group: string;
}

export interface WaveHost {
  id: string;
  name: string;
  siteName: string;
}

export interface RunbookWave {
  id: string;
  order: number;
  name: string;
  scope: PatchScope;
  allowReboot: boolean;
  requireApproval: boolean;
  hosts: WaveHost[];
  snapshotBeforePatch: boolean;
  requireBackupWithinHours: number | null;
  /** Pause nach dieser Gruppe in Minuten */
  pauseAfterMinutes: number | null;
  /** Regel: Hosts mit einem dieser Tags (kommagetrennt) */
  memberTags: string | null;
  /** Regel: Hosts dieser Site */
  memberSiteId: string | null;
  /** Regel: alle Hosts ohne anderen Plan */
  includeOthers: boolean;
  /** Effektive Mitglieder jetzt (ausgewählt, per Regel, alle übrigen) */
  members: WaveMember[];
  /** Nach den Updates alte Kernel entfernen (nur apt) */
  removeOldKernels: boolean;
  /** Container-Plan: nur passende Container (Muster, kommagetrennt); null = alle */
  containerInclude: string | null;
  /** Container-Plan: diese nie */
  containerExclude: string | null;
  /** Container-Plan: auch Apps mit eigenem Update-Skript (z. B. mailcow), wenn es eine neue Version gibt */
  runAppScripts?: boolean;
  /** Container-Plan: auch Portainer-Stacks, immer der ganze Stack */
  includePortainerStacks?: boolean;
}

export type PlanVia = "Host" | "Rule" | "Others";

export interface WaveMember {
  id: string;
  name: string;
  siteName: string;
  via: PlanVia;
}

export interface RunbookSchedule {
  enabled: boolean;
  days: number;
  start: string;
  durationMinutes: number;
  nextWindowStart: string | null;
  nextWindowEnd: string | null;
  lastWindowStart: string | null;
  lastWindowNote: string | null;
}

export interface RunSummary {
  id: string;
  runbookId: string;
  runbookName: string;
  status: RunStatus;
  requestedBy: string;
  createdAt: string;
  finishedAt: string | null;
  message: string | null;
  total: number;
  succeeded: number;
  failed: number;
  skipped: number;
  currentWave: number;
  currentWaveName: string | null;
  notAfter: string | null;
  resumeAt: string | null;
  target?: PlanTarget;
  /** reaktiver Lauf: was ihn ausgelöst hat */
  triggerReason?: string | null;
}

export interface Runbook {
  id: string;
  name: string;
  description: string | null;
  failurePolicy: FailurePolicy;
  schedule: RunbookSchedule;
  waves: RunbookWave[];
  lastRun: RunSummary | null;
  /** fehlt bei geteilten Sites älterer Server */
  target?: PlanTarget;
  /** null = Plan nach Zeitplan */
  reaction?: PlanReaction | null;
}

/** Der normale Patch-Plan (Betriebssystem, nach Zeitplan oder von Hand): Nur davon hat ein Host höchstens einen. */
export const isSystemPlan = (p: Runbook) => (p.target ?? "System") === "System" && !p.reaction;

export interface RunItem {
  id: number;
  hostId: string | null;
  hostName: string;
  status: RunItemStatus;
  jobId: string | null;
  message: string | null;
  startedAt: string | null;
  finishedAt: string | null;
  /** Portainer-Stacks, die der Lauf auf diesem Host neu ausrollt */
  stacks?: RunStack[] | null;
}

export interface RunStack {
  id: string;
  name: string;
  status: JobStatus;
  log: string | null;
}

export interface RunWave {
  order: number;
  name: string;
  scope: PatchScope;
  allowReboot: boolean;
  requireApproval: boolean;
  approved: boolean;
  items: RunItem[];
  snapshotBeforePatch: boolean;
  requireBackupWithinHours: number | null;
  removeOldKernels: boolean;
  containerInclude?: string | null;
  containerExclude?: string | null;
  runAppScripts?: boolean;
  includePortainerStacks?: boolean;
}

export interface RunDetail {
  run: RunSummary;
  waves: RunWave[];
}

export const isActiveRun = (s: RunStatus) => s === "Running" || s === "WaitingApproval" || s === "Paused";

/** "admin:max" → "max", "scheduler" → "Zeitplan", "trigger" → "Ereignis", "runbook:X" → "Ablauf X" */
export function describeRequester(requestedBy: string): string {
  if (requestedBy === "scheduler") return t("requester.scheduler");
  if (requestedBy === "trigger") return t("requester.trigger");
  if (requestedBy.startsWith("runbook:")) return t("requester.runbook", { name: requestedBy.slice(8) });
  return requestedBy.replace("admin:", "");
}

// --- Benachrichtigungen --------------------------------------------------------------------------

export type ChannelType = "Ntfy" | "Email" | "Webhook" | "Discord" | "Slack" | "Telegram";
export const notificationEvents = [
  "JobFailed",
  "JobSucceeded",
  "HostOffline",
  "HostOnline",
  "NewSecurityUpdates",
  "RunTriggered",
  "RunNeedsAttention",
  "RunFinished",
  "KevDetected",
  "FixAvailable",
  "ContainerUpdates",
  "FirmwareUpdates",
  "CertificateExpiring",
  "AgentUpdateFailed",
  "RebootCheckFailed",
  "ContainerStopped",
  "MonitoringDisconnected",
  "BackupProblem",
  "SharingActivity",
] as const;
export type NotificationEvent = (typeof notificationEvents)[number];

export interface ChannelConfig {
  url?: string | null;
  token?: string | null;
  secret?: string | null;
  smtpHost?: string | null;
  smtpPort?: number | null;
  smtpSecurity?: string | null;
  smtpUser?: string | null;
  smtpPassword?: string | null;
  from?: string | null;
  to?: string | null;
  chatId?: string | null;
}

export interface NotificationChannel {
  id: string;
  name: string;
  type: ChannelType;
  enabled: boolean;
  events: NotificationEvent[];
  siteId: string | null;
  config: ChannelConfig;
  lastSentAt: string | null;
  lastError: string | null;
  remoteSiteId: string | null;
  /** Aufmachung: Kurz, Standard, Ausführlich, Schick */
  style: NotificationStyle;
  /** Sammeln: 0 = sofort, sonst höchstens so viele Minuten */
  digestMinutes: number;
  /** Beim Sammeln trotzdem sofort */
  instantEvents: NotificationEvent[];
}

export const digestOptions = [0, 15, 30, 60, 120, 240] as const;
/** Vorgabe "sofort trotz Sammeln" (wie NotificationChannel.ImportantEvents auf dem Server) */
export const importantEvents: NotificationEvent[] = ["JobFailed", "HostOffline", "RunNeedsAttention", "KevDetected", "CertificateExpiring", "AgentUpdateFailed",
  "RebootCheckFailed", "ContainerStopped", "MonitoringDisconnected", "BackupProblem", "FixAvailable"];

export type NotificationStyle = "Short" | "Standard" | "Detailed" | "Rich";

// --- Regeln: Patchpausen und zurückgehaltene Updates ---------------------------------------------

export interface PatchFreeze {
  id: string;
  name: string;
  siteId: string | null;
  siteName: string | null;
  startsAt: string;
  endsAt: string;
  reason: string | null;
  createdBy: string;
  active: boolean;
}

export interface PackageHold {
  id: string;
  pattern: string;
  siteId: string | null;
  siteName: string | null;
  hostId: string | null;
  hostName: string | null;
  reason: string | null;
  expiresAt: string | null;
  createdBy: string;
  createdAt: string;
}

/** KB-Nummer aus einem Windows-Update-Titel ("… (KB5034441)"), sonst null. */
export function kbOf(title: string): string | null {
  const m = /\bKB\d{6,8}\b/i.exec(title);
  return m ? m[0].toUpperCase() : null;
}

/** KB-Artikel bei Microsoft (die Nummer ohne "KB" davor). */
export const kbArticleUrl = (kb: string) => `https://support.microsoft.com/help/${kb.replace(/^KB/i, "")}`;

/** Suche im Microsoft Update Catalog: dort liegt das vollständige Paket zum Herunterladen. */
export const updateCatalogUrl = (term: string) => `https://www.catalog.update.microsoft.com/Search.aspx?q=${encodeURIComponent(term)}`;

// --- Integrationen -------------------------------------------------------------------------------

export type IntegrationType = "Proxmox" | "HetznerCloud" | "Opnsense" | "ProxmoxBackup" | "Portainer";

export interface Integration {
  id: string;
  name: string;
  type: IntegrationType;
  siteId: string | null;
  baseUrl: string | null;
  tlsFingerprintSha256: string | null;
  keepSnapshots: number;
  enabled: boolean;
  lastCheckAt: string | null;
  lastError: string | null;
  mappedHosts: number;
  firmware: OpnsenseFirmware | null;
  /** Proxmox Backup Server: Kurzfassung des letzten Abrufs */
  backup: BackupSummary | null;
  /** Portainer: Kurzfassung des letzten Abrufs */
  portainer: PortainerSummary | null;
}

export interface PortainerSummary {
  version: string | null;
  environments: number;
  stacks: number;
  /** Stacks mit neuerem Image in der Registry */
  outdated: number;
  checkedAt: string;
}

/** Inventar → Stacks: Docker-Host mit Agent und seinen Containern (gruppiert wie im Containers-Reiter). */
export interface DockerHostStacks {
  id: string;
  name: string;
  siteName: string | null;
  containers: ContainerItem[];
  containerManagement?: ContainerManagement | null;
}

/** Inventar → Stacks: Docker-Stacks aus Portainer und von Docker-Hosts mit Agent. */
export interface StacksOverview {
  /** Schalter "Programm- und Container-Updates" (gilt auch für Stacks) */
  updatesEnabled: boolean;
  imageChecksEnabled: boolean;
  servers: PortainerServer[];
  /** Docker-Hosts mit Agent (Container aus der Inventur); fehlt bei älteren Servern */
  hosts?: DockerHostStacks[];
}

export interface PortainerEnvironment {
  id: number;
  name: string;
  /** 1 Docker, 2 Agent, 4 Edge Agent, 5–7 Kubernetes */
  type: number;
  /** 1 erreichbar, 2 nicht erreichbar */
  status: number;
  error: string | null;
}

export interface PortainerServer {
  id: string;
  name: string;
  siteName: string | null;
  baseUrl: string | null;
  enabled: boolean;
  lastCheckAt: string | null;
  lastError: string | null;
  version: string | null;
  freeze: { id: string; name: string; siteId: string | null; endsAt: string } | null;
  environments: PortainerEnvironment[];
  stacks: PortainerStack[];
  jobs: StackJob[];
}

export type StackUpdateState = "outdated" | "current" | "unknown";

export interface PortainerStack {
  id: number;
  name: string;
  type: "compose" | "swarm" | "kubernetes";
  environmentId: number;
  environmentName: string | null;
  active: boolean;
  git: boolean;
  gitRef: string | null;
  updatedAt: string | null;
  updateState: StackUpdateState;
  outdatedImages: number;
  containers: { name: string; service: string | null; image: string; state: string | null; imageState: "outdated" | "current" | "local" | "unknown" }[];
  lastJob: StackJob | null;
  /** Warum er nicht als Update zählt; "stackStopped" lässt sich von Hand trotzdem ausrollen */
  blocker: "kubernetes" | "portainerOff" | "portainerOffline" | "stackStopped" | "stackSelf" | null;
  /** Zählt als Update: neues Image, und nichts spricht dagegen, ihn auszurollen */
  updateAvailable: boolean;
}

export interface StackJob {
  id: string;
  stackId: number;
  stackName: string;
  status: JobStatus;
  requestedBy: string;
  createdAt: string;
  startedAt: string | null;
  finishedAt: string | null;
  summary: string | null;
  log: string | null;
}

export interface BackupSummary {
  version: string | null;
  datastores: number;
  failedTasks: number;
  staleGroups: number;
  groups: number;
  checkedAt: string;
}

export interface PbsDatastore {
  store: string;
  total: number | null;
  used: number | null;
  avail: number | null;
  error: string | null;
  estimatedFull: string | null;
  gcState: string | null;
  gcLastRun: string | null;
  gcNextRun: string | null;
}

export interface PbsTask {
  upid: string;
  type: string;
  workerId: string | null;
  start: string;
  end: string | null;
  /** "OK", "WARNINGS: n", "unknown" oder Fehlertext; null = läuft */
  status: string | null;
  user: string | null;
}

export interface PbsGroup {
  store: string;
  namespace: string;
  type: string;
  id: string;
  lastBackup: string | null;
  count: number;
  /** "ok", "failed" oder null (nie geprüft) */
  verifyState: string | null;
  owner: string | null;
  comment: string | null;
}

export interface PbsStatus {
  version: string | null;
  datastores: PbsDatastore[];
  failedTasks: PbsTask[];
  tasks: number;
  warnings: number;
  groups: PbsGroup[];
  checkedAt: string;
}

/** Backup-Job aus Proxmox VE (Datacenter → Backup). */
export interface PveBackupJob {
  id: string;
  enabled: boolean;
  schedule: string | null;
  storage: string | null;
  all: boolean;
  vmIds: string[];
  pool: string | null;
  exclude: string[];
  mode: string | null;
  comment: string | null;
  nextRun: string | null;
  node: string | null;
}

export interface PveBackupStatus {
  jobs: PveBackupJob[];
  /** nur mit Schalter "Backup-Jobs prüfen" */
  notBackedUp: { vmId: number; name: string | null; type: string | null }[] | null;
  failedTasks: { upid: string; node: string | null; guest: string | null; start: string; end: string | null; status: string }[] | null;
  checkedAt: string;
  error: string | null;
}

export interface BackupCluster {
  id: string;
  name: string;
  siteName: string | null;
  enabled: boolean;
  status: PveBackupStatus | null;
}

export interface BackupOverview {
  checksEnabled: boolean;
  servers: BackupServer[];
  clusters: BackupCluster[];
}

/** Proxmox Backup Server mit letztem Zustand (Inventar → Backups). */
export interface BackupServer {
  id: string;
  name: string;
  siteName: string | null;
  baseUrl: string | null;
  enabled: boolean;
  lastCheckAt: string | null;
  lastError: string | null;
  status: PbsStatus | null;
}

export interface OpnsenseFirmware {
  productVersion: string | null;
  latestVersion: string | null;
  updatesAvailable: boolean;
  packageUpdates: number;
  rebootRequired: boolean;
  statusMessage: string | null;
}

export type MonitoringProduct = "wazuh" | "checkmk";
export type MonitoringState = "missing" | "ok" | "otherTarget" | "outdated" | "tooNew" | "disconnected" | "unsupported" | "noTarget";
export type MonitoringAction = "install" | "configure" | "uninstall";

/** Ziel für Monitoring-Clients: Wazuh-Manager bzw. Checkmk-Site (je Site von AIOPatcher oder für alle). */
export interface MonitoringTarget {
  id: string;
  name: string;
  product: MonitoringProduct;
  siteId: string | null;
  siteName: string | null;
  address: string | null;
  port: number | null;
  protocol: string | null;
  enrollment: "new" | "keys";
  enrollmentPort: number | null;
  groups: string | null;
  managerVersion: string | null;
  siteUrl: string | null;
  receiverPort: number | null;
  registrationUser: string | null;
  onlyFrom: string | null;
  legacyPackageUrl: string | null;
  tlsFingerprintSha256: string | null;
  siteVersion: string | null;
  hasSecret: boolean;
  updatedAt: string;
  lastError: string | null;
}

export interface MonitoringClient {
  /** "wazuh", "wazuh5", "ossec", "checkmk-ctl", "checkmk-legacy", "checkmk-ini" */
  variant: string;
  version: string | null;
  serviceRunning: boolean;
  addresses: string[];
  connected: boolean | null;
  detail: string | null;
  canConfigure: boolean;
  held: boolean;
  seenAt: string;
  disconnectedSince: string | null;
}

/** Letzte Monitoring-Aktion (Job) für Host und Produkt. */
export interface MonitoringLastAction {
  jobId: string;
  action: MonitoringAction;
  status: JobStatus;
  summary: string | null;
  at: string;
}

export interface MonitoringProductState {
  product: MonitoringProduct;
  targetId: string | null;
  targetName: string | null;
  state: MonitoringState;
  client: MonitoringClient | null;
  lastAction: MonitoringLastAction | null;
}

export interface MonitoringHostRow {
  hostId: string;
  hostName: string;
  siteId: string;
  siteName: string | null;
  osFamily: OsFamily;
  osName: string | null;
  lastSeenAt: string | null;
  /** Agent kennt das Modul (sonst zu alt) */
  agentSupports: boolean;
  /** policy.json allowMonitoringChanges; null = noch nicht gemeldet */
  changesAllowed: boolean | null;
  scannedAt: string | null;
  products: MonitoringProductState[];
  /** Lite-Agent (Python/PowerShell-Skript): Freigabe direkt in policy.json */
  liteAgent: boolean;
}

export interface MonitoringOverview {
  enabled: boolean;
  targets: MonitoringTarget[];
  hosts: MonitoringHostRow[];
}

export interface ChangeResult {
  created: number;
  skipped: { hostId: string; hostName: string; reason: string }[];
  jobId: string | null;
}

export interface IntegrationTestResult {
  ok: boolean;
  message: string;
  presentedFingerprint: string | null;
}

export interface MachineInfo {
  externalId: string;
  name: string;
  status: string | null;
  addresses: string[];
}

/** Zuordnung eines Hosts zu einer Proxmox-VM bzw. einem Hetzner-Server (für Listen). */
export interface HostMapping {
  integrationId: string;
  integrationName: string;
  type: IntegrationType;
  /** Proxmox "node/qemu/131", Hetzner Server-ID */
  externalId: string;
  manual: boolean;
}

/** Settings → Integrations → Zuordnen: VM bzw. Server mit zugeordnetem Host. */
export interface MappingMachine {
  externalId: string;
  name: string;
  status: string | null;
  hostId: string | null;
  hostName: string | null;
  /** Von Hand gesetzt; Auto-map lässt die Zuordnung in Ruhe. */
  manual: boolean;
  /** Zugeordnet, aber beim Anbieter nicht (mehr) vorhanden. */
  missing: boolean;
}

export interface MappingHost {
  id: string;
  name: string;
  hostname: string;
  integrationId: string | null;
  externalId: string | null;
  /** Schon zugeordnet: VM-Name bzw. "Integration · Maschine". */
  mappedTo: string | null;
  siteName: string | null;
}

export interface MappingOverview {
  machines: MappingMachine[];
  hosts: MappingHost[];
}

// --- Programme -----------------------------------------------------------------------------------

export interface SoftwareItem {
  id: number;
  name: string;
  version: string | null;
  publisher: string | null;
  source: "dpkg" | "snap" | "registry" | "winget";
  packageId: string | null;
  availableVersion: string | null;
  vendorUrl: string | null;
  infoUrl: string | null;
}

export interface SoftwareSummary {
  name: string;
  source: string;
  packageId: string | null;
  hosts: number;
  outdated: number;
  versions: string[];
  availableVersion: string | null;
  infoUrl: string | null;
}

// --- Auslastung ------------------------------------------------------------------------------------

export interface DiskUsage {
  mount: string;
  fileSystem: string | null;
  total: number;
  used: number;
}

export interface ContainerUsage {
  name: string;
  cpuPercent: number;
  memoryUsed: number;
  memoryLimit: number | null;
}

export interface HostMetrics {
  uptime: string;
  cpuPercent: number;
  cpuCores: number;
  memoryTotal: number;
  memoryUsed: number;
  swapTotal: number | null;
  swapUsed: number | null;
  load: number[] | null;
  disks: DiskUsage[];
  containers: ContainerUsage[] | null;
}

export interface MetricPoint {
  at: string;
  cpu: number;
  memory: number;
  disk: number | null;
}

export interface HostMetricsResponse {
  at: string | null;
  latest: HostMetrics | null;
  series: MetricPoint[];
}

export interface HostUtilization {
  id: string;
  name: string;
  siteName: string;
  osFamily: OsFamily;
  lastSeenAt: string | null;
  at: string | null;
  cpu: number | null;
  cores: number | null;
  memoryUsed: number | null;
  memoryTotal: number | null;
  disk: number | null;
  diskMount: string | null;
  containers: number | null;
  recent: MetricPoint[];
}

/** Proxmox /cluster/resources: cpu = Anteil 0..1 der zugewiesenen Kerne; disk bei VMs immer 0 (meldet Proxmox nicht). */
export interface ProxmoxResource {
  type: "node" | "qemu" | "lxc" | "storage";
  id: string;
  name: string;
  node: string | null;
  vmId: number | null;
  status: string | null;
  cpu: number | null;
  maxCpu: number | null;
  memory: number | null;
  maxMemory: number | null;
  disk: number | null;
  maxDisk: number | null;
  uptimeSeconds: number | null;
  externalId: string | null;
}

export interface ProxmoxUtilization {
  integrationId: string;
  name: string;
  at: string | null;
  error: string | null;
  /** manual: Zuordnung von Hand gesetzt */
  resources: { resource: ProxmoxResource; hostId: string | null; hostName: string | null; manual?: boolean }[];
}

export interface Utilization {
  enabled: boolean;
  hosts: HostUtilization[];
  proxmox: ProxmoxUtilization[];
}
