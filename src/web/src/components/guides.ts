// Kurzanleitungen für Integrationen, Benachrichtigungen und API. Bewusst als Daten (nicht als i18n-Schlüssel),
// weil Schritte und Befehle zusammengehören. Platzhalter: {origin} = Adresse des Dashboards.

export interface GuideStep {
  text: string;
  code?: string;
}

export interface Guide {
  title: string;
  steps: GuideStep[];
  note?: string;
}

export type GuideTopic = "Proxmox" | "HetznerCloud" | "Opnsense" | "ProxmoxBackup" | "Portainer" | "Ntfy" | "Email" | "Discord" | "Slack" | "Telegram" | "Webhook" | "Api"
  | "WindowsUpdateFailed";

const de: Record<GuideTopic, Guide> = {
  Proxmox: {
    title: "Proxmox VE anbinden",
    steps: [
      { text: "Auf dem Proxmox-Host (Shell als root) eine Rolle mit genau den nötigen Rechten anlegen:", code: 'pveum role add AIOPatcher -privs "VM.Audit VM.Snapshot Datastore.Audit Sys.Audit"' },
      { text: "Einen eigenen Benutzer anlegen:", code: "pveum user add aiopatcher@pve" },
      { text: "Rechte vergeben:", code: "pveum aclmod / -user aiopatcher@pve -role AIOPatcher" },
      { text: "API-Token erzeugen. Das ausgegebene „value“ ist das Secret (wird nur einmal angezeigt):", code: "pveum user token add aiopatcher@pve dashboard --privsep 0" },
      { text: "Hier als Token eintragen: aiopatcher@pve!dashboard=<value>. URL: https://<proxmox>:8006" },
      { text: "„Verbindung testen“: Beim selbstsignierten Zertifikat erscheint der Fingerprint, „Diesem Zertifikat vertrauen“ klicken." },
      { text: "„Automatisch zuordnen“ verknüpft Hosts mit gleichnamigen VMs. Danach unter Prüfen → Hosts den Snapshot-Test machen." },
    ],
    note: "AIOPatcher legt nur Snapshots an und löscht eigene (aiop_…). Es startet, stoppt oder löscht keine VMs.",
  },
  HetznerCloud: {
    title: "Hetzner Cloud anbinden",
    steps: [
      { text: "In der Hetzner Cloud Console das Projekt öffnen → Sicherheit → API-Tokens → Token generieren." },
      { text: "Berechtigung „Lesen & Schreiben“ wählen (Snapshots anlegen und löschen)." },
      { text: "Token hier eintragen, die URL bleibt leer. Ein Token gilt für genau ein Projekt; mehrere Projekte = mehrere Integrationen." },
      { text: "„Automatisch zuordnen“ verknüpft Hosts mit gleichnamigen Servern." },
    ],
    note: "Snapshots kosten bei Hetzner Speicher (pro GB und Monat). „Snapshots behalten“ begrenzt die Anzahl. Für die Backup-Prüfung muss beim Server „Backups“ aktiviert sein.",
  },
  Opnsense: {
    title: "OPNsense anbinden",
    steps: [
      { text: "System → Zugang → Gruppen: neue Gruppe „aiopatcher“ mit den Rechten „System: Firmware“ und „Diagnostics: ARP Table“." },
      { text: "System → Zugang → Benutzer: Benutzer „aiopatcher“ anlegen, in die Gruppe aufnehmen, Login-Shell keine." },
      { text: "Beim Benutzer unter „API-Schlüssel“ auf + klicken. Die heruntergeladene Datei enthält key und secret." },
      { text: "Hier als key:secret eintragen, URL https://<firewall>. Mit einer Site verknüpfen, damit die ARP-Tabelle ins IPAM übernommen wird." },
    ],
    note: "Ein Firmware-Update startet die Firewall ggf. neu und unterbricht kurz das Netz, auch den VPN-Zugang zu diesem Dashboard.",
  },
  ProxmoxBackup: {
    title: "Proxmox Backup Server anbinden",
    steps: [
      { text: "Auf dem PBS (Shell als root) einen eigenen Benutzer anlegen:", code: "proxmox-backup-manager user create aiopatcher@pbs" },
      { text: "API-Token erzeugen. Das ausgegebene „value“ ist das Secret (wird nur einmal angezeigt):", code: "proxmox-backup-manager user generate-token aiopatcher@pbs dashboard" },
      { text: "Nur-Lese-Rechte vergeben (Rolle Audit: Datastores, Backups und alle Tasks lesen), für Benutzer und Token:", code: "proxmox-backup-manager acl update / Audit --auth-id aiopatcher@pbs\nproxmox-backup-manager acl update / Audit --auth-id 'aiopatcher@pbs!dashboard'" },
      { text: "Hier als Token eintragen: aiopatcher@pbs!dashboard:<value> (Doppelpunkt, nicht =). URL: https://<pbs>:8007" },
      { text: "„Verbindung testen“: Beim selbstsignierten Zertifikat erscheint der Fingerprint, „Diesem Zertifikat vertrauen“ klicken." },
    ],
    note: "AIOPatcher liest nur: Datastores, Tasks und Backup-Gruppen. Es startet, löscht oder ändert nichts auf dem PBS. Den PBS-Host selbst patcht der normale Agent.",
  },
  Portainer: {
    title: "Portainer anbinden",
    steps: [
      { text: "In Portainer oben rechts auf den Benutzer → „My account“ → „Access tokens“ → „Add access token“. Am besten mit einem eigenen Benutzer, der die Stacks verwalten darf (z. B. Administrator oder Rolle „Environment administrator“ in den Umgebungen)." },
      { text: "Das Token (beginnt mit ptr_) wird nur einmal angezeigt. Hier als Access Token eintragen." },
      { text: "URL: https://<portainer>:9443. Beim selbstsignierten Zertifikat „Verbindung testen“ und „Diesem Zertifikat vertrauen“ klicken." },
      { text: "Die Stacks erscheinen unter Inventar → Stacks. „Stack aktualisieren“ zieht die Images neu und rollt den Stack neu aus, wie „Pull and redeploy“ in Portainer." },
    ],
    note: "Stacks aus Portainer liegen im Datenvolume von Portainer, nicht im Dateisystem des Hosts; deshalb laufen ihre Updates über die Portainer-API und nicht über den Agent. Updates brauchen den Schalter „Programm- und Container-Updates“.",
  },
  Ntfy: {
    title: "ntfy aufs Smartphone",
    steps: [
      { text: "App „ntfy“ installieren (Android/iOS) oder einen eigenen ntfy-Server betreiben." },
      { text: "In der App ein Topic abonnieren. Auf ntfy.sh einen schwer erratbaren Namen wählen, z. B.:", code: "aiopatcher-7f3c9d2a" },
      { text: "Hier als URL eintragen:", code: "https://ntfy.sh/aiopatcher-7f3c9d2a" },
      { text: "Bei eigenem Server mit Zugriffsschutz zusätzlich ein Access-Token eintragen." },
    ],
  },
  Email: {
    title: "E-Mail",
    steps: [
      { text: "SMTP-Server deines Mailanbieters eintragen, meist Port 587 mit STARTTLS." },
      { text: "Benutzer und Passwort des Absender-Postfachs. Bei Gmail/Outlook ein App-Passwort verwenden." },
      { text: "Mehrere Empfänger mit Komma trennen. Danach unter Prüfen eine Testnachricht schicken." },
    ],
    note: "Port 465 (SMTPS) wird nicht unterstützt, bitte 587 verwenden.",
  },
  Discord: {
    title: "Discord",
    steps: [
      { text: "Kanaleinstellungen → Integrationen → Webhooks → Neuer Webhook." },
      { text: "„Webhook-URL kopieren“ und hier einfügen." },
    ],
  },
  Slack: {
    title: "Slack",
    steps: [
      { text: "Unter api.slack.com/apps eine App anlegen und „Incoming Webhooks“ aktivieren." },
      { text: "„Add New Webhook to Workspace“, Kanal wählen, URL kopieren und hier einfügen." },
    ],
  },
  Telegram: {
    title: "Telegram",
    steps: [
      { text: "In Telegram @BotFather öffnen, /newbot senden und den Anweisungen folgen. Du bekommst einen Bot-Token." },
      { text: "Dem neuen Bot eine Nachricht schreiben (sonst darf er dir nicht schreiben)." },
      { text: "Chat-ID herausfinden: im Browser öffnen und bei „chat“ die „id“ ablesen:", code: "https://api.telegram.org/bot<TOKEN>/getUpdates" },
      { text: "Bot-Token und Chat-ID hier eintragen." },
    ],
  },
  Webhook: {
    title: "Eigener Webhook",
    steps: [
      { text: "AIOPatcher schickt pro Ereignis ein POST mit JSON: event, severity, title, message, siteId, hostId, url, timestamp." },
      { text: "Mit Signatur-Schlüssel steht im Header X-AIOPatcher-Signature: sha256=<HMAC des Bodys>. So prüfen (Python):", code: "hmac.new(secret.encode(), body, hashlib.sha256).hexdigest() == header.removeprefix('sha256=')" },
      { text: "Passt z. B. zu n8n, Node-RED, Home Assistant (Webhook-Trigger) oder einem Ticketsystem." },
    ],
  },
  Api: {
    title: "API benutzen",
    steps: [
      { text: "Einstellungen → API-Tokens → Token erstellen (Betrachter für Lesen, Operator für Jobs)." },
      { text: "Bei jeder Anfrage mitschicken:", code: 'curl -H "Authorization: Bearer aiop_…" {origin}/api/overview' },
      { text: "Bericht als CSV:", code: 'curl -H "Authorization: Bearer aiop_…" "{origin}/api/reports/patch.csv?days=30" -o report.csv' },
      { text: "Alle Hosts scannen (Operator-Token):", code: 'curl -X POST -H "Authorization: Bearer aiop_…" -H "Content-Type: application/json" -d \'{"hostIds":["<id>"],"type":"Scan"}\' {origin}/api/jobs/bulk' },
      { text: "Alle Endpunkte stehen auf der API-Seite; die Beschreibung als OpenAPI unter {origin}/api/openapi/v1.json." },
    ],
  },
  WindowsUpdateFailed: {
    title: "Windows-Update lässt sich nicht installieren",
    steps: [
      { text: "Fehlercode und KB-Nummer notieren: beide stehen oben in der roten Meldung, ausführlich im Job-Log." },
      { text: "Komponentenspeicher prüfen und reparieren: im Updates-Reiter des Hosts „Windows-Update reparieren“ (läuft als Job mit Live-Log). Ohne den Schalter „Update-Pakete von Hand“ dasselbe auf dem Host als Administrator:", code: "DISM /Online /Cleanup-Image /RestoreHealth\nsfc /scannow" },
      { text: "Danach im Dashboard noch einmal „Updates installieren“ auf dem Host. Geht es durch, ist der Fall erledigt." },
      { text: "Bleibt der Fehler: „Im Update-Katalog suchen“ anklicken und das vollständige Paket für die Architektur des Hosts (x64, arm64) herunterladen – dazu das neueste Servicing-Stack-Update (SSU) derselben Windows-Version." },
      { text: "„Paket installieren“ anklicken und die Datei hochladen (oder im Katalog den Download-Link kopieren und einfügen). Ist ein SSU dabei: dieses zuerst, dann das Update – ein Paket je Job." },
      { text: "Ohne den Schalter: Pakete auf den Host kopieren und von Hand installieren, SSU zuerst:", code: "dism /Online /Add-Package /PackagePath:C:\\Temp\\ssu.msu\ndism /Online /Add-Package /PackagePath:C:\\Temp\\update.msu" },
      { text: "Neu starten, dann im Dashboard „Scannen“ – das Update verschwindet aus der Liste." },
      { text: "Soll es vorerst nicht mehr versucht werden (z. B. bis Microsoft es repariert): „Zurückhalten“ mit Grund und Frist. Dann hält es auch den Patch-Plan nicht mehr auf." },
    ],
    note: "AIOPatcher durchsucht den Katalog nicht selbst: er hat keine verlässliche Schnittstelle, und welches Paket passt, entscheidet besser ein Mensch. Der Server holt nur genau die Datei, deren Link du einfügst, und der Host prüft vor dem Installieren die Prüfsumme.",
  },
};

const en: Record<GuideTopic, Guide> = {
  Proxmox: {
    title: "Connect Proxmox VE",
    steps: [
      { text: "On the Proxmox host (shell as root) create a role with exactly the required privileges:", code: de.Proxmox.steps[0].code },
      { text: "Create a dedicated user:", code: de.Proxmox.steps[1].code },
      { text: "Grant the role:", code: de.Proxmox.steps[2].code },
      { text: "Create an API token. The printed \"value\" is the secret (shown only once):", code: de.Proxmox.steps[3].code },
      { text: "Enter it here as token: aiopatcher@pve!dashboard=<value>. URL: https://<proxmox>:8006" },
      { text: "\"Test connection\": with a self-signed certificate the fingerprint is shown, click \"Trust this certificate\"." },
      { text: "\"Auto-map\" links hosts to VMs with the same name. Then run the snapshot test under Checks → Hosts." },
    ],
    note: "AIOPatcher only creates snapshots and deletes its own (aiop_…). It never starts, stops or deletes VMs.",
  },
  HetznerCloud: {
    title: "Connect Hetzner Cloud",
    steps: [
      { text: "In the Hetzner Cloud Console open the project → Security → API tokens → Generate token." },
      { text: "Choose \"Read & Write\" (create and delete snapshots)." },
      { text: "Enter the token here and leave the URL empty. A token covers exactly one project; several projects = several integrations." },
      { text: "\"Auto-map\" links hosts to servers with the same name." },
    ],
    note: "Snapshots use billable storage at Hetzner. \"Snapshots to keep\" limits the number. For the backup check, \"Backups\" must be enabled on the server.",
  },
  Opnsense: {
    title: "Connect OPNsense",
    steps: [
      { text: "System → Access → Groups: new group \"aiopatcher\" with the privileges \"System: Firmware\" and \"Diagnostics: ARP Table\"." },
      { text: "System → Access → Users: create user \"aiopatcher\", add it to the group, no login shell." },
      { text: "At the user under \"API keys\" click +. The downloaded file contains key and secret." },
      { text: "Enter it here as key:secret, URL https://<firewall>. Link it to a site so the ARP table goes into IPAM." },
    ],
    note: "A firmware update may reboot the firewall and briefly interrupt the network, including VPN access to this dashboard.",
  },
  ProxmoxBackup: {
    title: "Connect Proxmox Backup Server",
    steps: [
      { text: "On the PBS (shell as root), create a dedicated user:", code: "proxmox-backup-manager user create aiopatcher@pbs" },
      { text: "Create an API token. The \"value\" shown is the secret (displayed only once):", code: "proxmox-backup-manager user generate-token aiopatcher@pbs dashboard" },
      { text: "Grant read-only rights (role Audit: read datastores, backups and all tasks), for the user and the token:", code: "proxmox-backup-manager acl update / Audit --auth-id aiopatcher@pbs\nproxmox-backup-manager acl update / Audit --auth-id 'aiopatcher@pbs!dashboard'" },
      { text: "Enter as token here: aiopatcher@pbs!dashboard:<value> (colon, not =). URL: https://<pbs>:8007" },
      { text: "\"Test connection\": for a self-signed certificate the fingerprint appears; click \"Trust this certificate\"." },
    ],
    note: "AIOPatcher only reads: datastores, tasks and backup groups. It does not start, delete or change anything on the PBS. The normal agent patches the PBS host itself.",
  },
  Portainer: {
    title: "Connect Portainer",
    steps: [
      { text: "In Portainer, click the user at the top right → \"My account\" → \"Access tokens\" → \"Add access token\". Ideally use a dedicated user that may manage the stacks (e.g. administrator, or the role \"Environment administrator\" in the environments)." },
      { text: "The token (starts with ptr_) is shown only once. Enter it here as the access token." },
      { text: "URL: https://<portainer>:9443. For a self-signed certificate click \"Test connection\" and then \"Trust this certificate\"." },
      { text: "The stacks appear under Inventory → Stacks. \"Update stack\" pulls the images again and redeploys the stack, like \"Pull and redeploy\" in Portainer." },
    ],
    note: "Portainer keeps its stacks in its own data volume, not in the host's file system, so they are updated through the Portainer API rather than the agent. Updates need the \"Program and container updates\" switch.",
  },
  Ntfy: {
    title: "ntfy to your phone",
    steps: [
      { text: "Install the \"ntfy\" app (Android/iOS) or run your own ntfy server." },
      { text: "Subscribe to a topic in the app. On ntfy.sh pick a hard-to-guess name, e.g.:", code: de.Ntfy.steps[1].code },
      { text: "Enter this URL here:", code: de.Ntfy.steps[2].code },
      { text: "For your own server with access control, also enter an access token." },
    ],
  },
  Email: {
    title: "Email",
    steps: [
      { text: "Enter your mail provider's SMTP server, usually port 587 with STARTTLS." },
      { text: "User and password of the sender mailbox. For Gmail/Outlook use an app password." },
      { text: "Separate several recipients with commas. Then send a test message under Checks." },
    ],
    note: "Port 465 (SMTPS) is not supported, please use 587.",
  },
  Discord: {
    title: "Discord",
    steps: [
      { text: "Channel settings → Integrations → Webhooks → New webhook." },
      { text: "\"Copy webhook URL\" and paste it here." },
    ],
  },
  Slack: {
    title: "Slack",
    steps: [
      { text: "Create an app at api.slack.com/apps and enable \"Incoming Webhooks\"." },
      { text: "\"Add New Webhook to Workspace\", pick a channel, copy the URL and paste it here." },
    ],
  },
  Telegram: {
    title: "Telegram",
    steps: [
      { text: "Open @BotFather in Telegram, send /newbot and follow the instructions. You get a bot token." },
      { text: "Send a message to the new bot (otherwise it may not write to you)." },
      { text: "Find the chat ID: open in the browser and read \"id\" under \"chat\":", code: de.Telegram.steps[2].code },
      { text: "Enter bot token and chat ID here." },
    ],
  },
  Webhook: {
    title: "Custom webhook",
    steps: [
      { text: "AIOPatcher sends a POST with JSON per event: event, severity, title, message, siteId, hostId, url, timestamp." },
      { text: "With a signing secret the header X-AIOPatcher-Signature: sha256=<HMAC of the body> is set. Verify it (Python):", code: de.Webhook.steps[1].code },
      { text: "Works with n8n, Node-RED, Home Assistant (webhook trigger) or a ticket system." },
    ],
  },
  Api: {
    title: "Using the API",
    steps: [
      { text: "Settings → API tokens → Create token (Viewer for reading, Operator for jobs)." },
      { text: "Send it with every request:", code: de.Api.steps[1].code },
      { text: "Report as CSV:", code: de.Api.steps[2].code },
      { text: "Scan hosts (Operator token):", code: de.Api.steps[3].code },
      { text: "All endpoints are listed on the API page; the OpenAPI description is at {origin}/api/openapi/v1.json." },
    ],
  },
  WindowsUpdateFailed: {
    title: "A Windows update will not install",
    steps: [
      { text: "Note the error code and the KB number: both are in the red message above, in full in the job log." },
      { text: "Check and repair the component store: press \"Repair Windows servicing\" on the host's Updates tab (it runs as a job with a live log). Without the \"Update packages by hand\" switch, the same on the host as administrator:", code: de.WindowsUpdateFailed.steps[1].code },
      { text: "Then press \"Install updates\" on the host again. If it goes through, you are done." },
      { text: "If the error stays: press \"Search in the Update Catalog\" and download the full package for the host's architecture (x64, arm64) – plus the latest servicing stack update (SSU) for the same Windows version." },
      { text: "Press \"Install package\" and upload the file (or copy the download link in the catalog and paste it). If an SSU is involved, install that one first, then the update – one package per job." },
      { text: "Without the switch: copy both to the host and install them by hand, the SSU first:", code: de.WindowsUpdateFailed.steps[5].code },
      { text: "Reboot, then press \"Scan\" in the dashboard – the update disappears from the list." },
      { text: "To stop trying it for now (e.g. until Microsoft fixes it): \"Hold this update\" with a reason and a deadline. It then no longer holds up the patch plan either." },
    ],
    note: "AIOPatcher does not search the catalog itself: it has no dependable interface, and which package fits is better decided by a person. The server fetches exactly the file whose link you paste, and the host checks the checksum before installing.",
  },
};

export const guides = { de, en };
