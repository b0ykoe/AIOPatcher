# AIOPatcher

Lean, self-hosted patch dashboard for homelabs and small IT environments:
patch Linux (Ubuntu/Debian/Proxmox VE/PBS) and Windows servers, multiple sites, IPAM light.

- Architecture & decisions: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- Setting up the server (VM, Docker, backups, updates): [docs/SERVER-SETUP.md](docs/SERVER-SETUP.md)

## Quick start (about 15 minutes)

**Requirements:** a Debian/Ubuntu server or VM on x64 (2 GB RAM is enough, e.g. Hetzner CX22 or a VM in the homelab)
with a fixed IP. The setup pulls the prebuilt release image; building it yourself (`--build`) needs about 4 GB RAM and
10 GB disk space.

### The three ports

AIOPatcher listens on three ports. Knowing them makes every layout below easy:

| Port | What | Who connects | Behind a reverse proxy? |
|---|---|---|---|
| **9443** | Dashboard (HTTPS) | browsers, or your reverse proxy | yes, with scheme **https** |
| **8443** | Agent API (mTLS) | agents in your network or VPN | **never**: agents log in with a client certificate, a proxy would break it |
| **8080** | Agent proxy port (HTTP, signed requests) | your reverse proxy, for agents outside | yes, that is what it is for; reachable from the LAN only |

**Name of the server** (`--hostname`): the address the agents in your network use to reach port 8443 directly. That is
the internal IP (`10.0.0.5`) or an internal DNS name pointing to it (e.g. an override in OPNsense: `patch.home.arpa`),
not a name that goes through Cloudflare or your reverse proxy. Exception: with the built-in Traefik/nginx and Let's
Encrypt (layout C) it is the public name; without your own domain, `<ip-with-dashes>.nip.io` works, e.g. `1-2-3-4.nip.io`.

### Choose your layout

| Layout | Typical for | Setup options | Dashboard at |
|---|---|---|---|
| **A: internal, direct** | homelab without a domain | `--proxy none` | `https://10.0.0.5:9443` (certificate of the AIOPatcher CA, import `ca.crt` once to silence the warning) |
| **B: behind your existing reverse proxy** | Nginx Proxy Manager, Traefik, Caddy … already running | `--proxy external --proxy-net <proxy-ip>` | `https://patch.example.com` through your proxy |
| **C: standalone with its own proxy** | VPS with a public name | `--proxy traefik --tls letsencrypt --email you@example.com` (or `--proxy nginx`) | `https://patch.example.com` |

In every layout, hosts outside your network (cloud) can be added later through a public address of your reverse proxy
(see [Hosts outside](#hosts-outside-cloud-through-your-own-reverse-proxy)). A worked example for layout B with Cloudflare,
OPNsense and Nginx Proxy Manager follows [below](#example-cloudflare--opnsense--nginx-proxy-manager--vm).

### 1. Get the code onto the server

```bash
sudo git clone https://github.com/b0ykoe/AIOPatcher.git /opt/aiopatcher/src
```

Without internet access to GitHub on the server: from your own machine, in the repo (adjust the IP), then unpack it:

```bash
git archive --format=tar.gz -o aiopatcher.tar.gz main && scp aiopatcher.tar.gz root@10.0.0.5:/root/
```

```bash
mkdir -p /opt/aiopatcher/src && tar -xzf /root/aiopatcher.tar.gz -C /opt/aiopatcher/src
```

### 2. Run the setup

```bash
sudo bash /opt/aiopatcher/src/deploy/setup.sh
```

It asks:

| Question | Choices |
|---|---|
| Name or IP | see *Name of the server* above |
| Dashboard access | **direct** on 9443 · **Traefik** on 443 · **nginx** on 443 · **existing proxy** (Nginx Proxy Manager or similar) |
| Certificate (with Traefik/nginx) | **Let's Encrypt** (publicly reachable) · **internal** (AIOPatcher CA, for the homelab) · **own files** |
| IP of the existing proxy | only for *existing proxy*: its IP, so AIOPatcher sees the real client IPs |
| Networks for the dashboard | private networks plus the IP you are connecting from via SSH (also applies to port 8080) |
| Firewall | ufw: SSH, agents (8443), dashboard and proxy port only from these networks |
| Image | **release from GitHub** (default: no build, updates bring releases only) · **build here** (forks, own changes, arm64; updates bring every commit of the branch) |
| Auto-Update | update automatically at night (with backup and rollback) or manually |

Or give the answers directly, one line per layout:

```bash
# A: internal, direct
sudo bash /opt/aiopatcher/src/deploy/setup.sh --hostname 10.0.0.5 --proxy none --allow 10.0.0.0/8
# B: behind your existing reverse proxy at 10.0.0.2
sudo bash /opt/aiopatcher/src/deploy/setup.sh --hostname 10.0.0.5 --proxy external --proxy-net 10.0.0.2/32 --allow 10.0.0.0/8
# C: standalone VPS with Traefik and Let's Encrypt
sudo bash /opt/aiopatcher/src/deploy/setup.sh --hostname patch.example.com --proxy traefik --tls letsencrypt --email you@example.com
```

It then installs Docker (if needed), pulls the image, writes `/opt/aiopatcher/docker-compose.yml` (and the Traefik or
nginx configuration), sets up the firewall, starts everything and shows the **dashboard URL, setup token and CA
fingerprint**.

- `--yes` accepts the defaults without asking, `--help` shows all options, `--dry-run` only generates the files for review.
- Running it again is safe: the answers from the last run (`/opt/aiopatcher/setup.conf`) become the suggestions,
  configurations are backed up first, data is kept. Updates do not need it (see below).
- Hetzner: in addition to ufw, you may need to open the Cloud Firewall (8443 for everyone, dashboard only for you).
- Manually instead of the script: [deploy/docker-compose.yml](deploy/docker-compose.yml) plus [deploy/.env.example](deploy/.env.example)
  as `.env` next to it (only `AIOPATCHER_HOSTNAME` is required), hardened variant in
  [docs/SERVER-SETUP.md](docs/SERVER-SETUP.md), proxies in [docs/REVERSE-PROXY.md](docs/REVERSE-PROXY.md).

### 3. Sign in

Open the dashboard, enter the **setup token**, set up your account and authenticator (or a passkey). Then check
**Settings → Checks**: everything should be green. Behind a reverse proxy, "Reverse proxy / client IP" must show your own
IP, not that of the proxy.

**Getting started** (left sidebar, or search with Ctrl+K) then guides you through the basics: first host, patch
plan, notifications. Below, under *Discover more*, it shows what else AIOPatcher can do (public access, passkeys,
compliance templates, Proxmox/PBS, monitoring clients, update by click …), each with one button to set it up. Hide what
you don't need with *Not needed*.

### 4. Add hosts

- **Hosts in your network:** *Add host* shows one install command per system. The hosts need to reach port 8443 of the
  server (between VLANs: a firewall rule to `10.0.0.5:8443`).
- **The server itself:** enroll it like any other host and add `--allow-server-update` to the command. The update notice
  then gets an **Update now** button (see [Updating](#updating-aiopatcher)).
- **Hosts outside (cloud):** set up a public address once under **Settings → Public access**. From then on *Add host*
  gives one command for every host: it tries the server directly first and falls back to the public address.
- **Local policy:** *Add host* also sets what the host allows (all or only security updates, reboots, firewall/SSH/user
  changes, monitoring clients, more under *More options*). It is written into the host's `policy.json` and cannot be
  changed by the server later.

### Example: Cloudflare → OPNsense → Nginx Proxy Manager → VM

A common homelab setup (layout B): Cloudflare in front, OPNsense forwards 443 to Nginx Proxy Manager (NPM, `10.0.0.2`),
AIOPatcher runs on a VM (`10.0.0.5`).

```
Browser ────> Cloudflare ─> OPNsense (NAT 443) ─> NPM 10.0.0.2 ─https─> AIOPatcher 10.0.0.5:9443   dashboard
Cloud host ─> Cloudflare ─> OPNsense (NAT 443) ─> NPM 10.0.0.2 ─http──> AIOPatcher 10.0.0.5:8080   agents outside
LAN host ──────────────────────────── mTLS ──────────────────────────> AIOPatcher 10.0.0.5:8443   agents inside
```

1. **Setup** on the VM:
   ```bash
   sudo bash /opt/aiopatcher/src/deploy/setup.sh --hostname 10.0.0.5 --proxy external --proxy-net 10.0.0.2/32 --allow 10.0.0.0/8
   ```
2. **Cloudflare DNS:** `agents.example.com` → your public IP, *Proxied*. SSL/TLS mode **Full (strict)**.
   For the dashboard, decide:
   - **internal only** (recommended): no record at Cloudflare. In OPNsense under *Services → Unbound DNS → Overrides*
     point `patch.example.com` to `10.0.0.2`, and give the NPM proxy host an access list with your networks only.
   - **public** (at your own risk): `patch.example.com` → your public IP, *Proxied*. See the notes below.
3. **NPM**, *Hosts → Proxy Hosts*:

   | Domain | Scheme | Forward host | Port | Access list |
   |---|---|---|---|---|
   | `patch.example.com` | **https** | `10.0.0.5` | **9443** | your networks (internal only) or public |
   | `agents.example.com` | **http** | `10.0.0.5` | **8080** | public |

   Tab *SSL*: a certificate browsers trust, e.g. Let's Encrypt. For a name that only exists internally, use the DNS
   challenge (Cloudflare API token with `Zone:DNS:Edit`). A Cloudflare Origin certificate only works for names that go
   through Cloudflare. *Websockets Support* is not needed.
4. **AIOPatcher:** under **Settings → Public access** enter `https://agents.example.com` (and the dashboard address if
   it is public) and run the test command shown there. It reports live whether the call came through Cloudflare.
5. **OPNsense:** no port forwards for 8443, 8080 or 9443. Internal networks need a rule to `10.0.0.5:8443`.

**Common mistakes:**

| Symptom | Cause |
|---|---|
| 400 "The plain HTTP request was sent to HTTPS port" | proxy host for the dashboard uses scheme `http`; 9443 needs **https** |
| agents outside cannot connect | agent proxy host points to 8443; it must be **8080** (8443 is mTLS) |
| 403 or a challenge page for agents | Cloudflare Bot Fight Mode / WAF; add a WAF *Skip* rule for the path `/agent/` |
| everyone locked out after a few failed logins, the audit log shows one IP | `--proxy-net` missing: AIOPatcher sees only the proxy's IP |
| internal name does not resolve | DNS rebind protection (OPNsense, router, Pi-hole) blocks public names pointing to private IPs; use a host override |

**Public dashboard:** possible, at your own risk. Then: 2FA or a passkey for every account (or SSO), SSL/TLS
**Full (strict)**, and ideally Cloudflare Access (Zero Trust) or a WAF rule (e.g. by country) in front of the dashboard
name only, never in front of the agents name. Keep in mind that an admin account controls every enrolled host, within
what the host's local policy allows.

### With Portainer

Prebuilt image, no setup script, via app template:

1. Once, enter under *Settings → App Templates → URL* and save:
   `https://raw.githubusercontent.com/b0ykoe/AIOPatcher/main/deploy/portainer-templates.json`
2. *App Templates* → search for "AIOPatcher" → fill in *Hostname or IP* (the one the agents use to reach the
   server) → *Deploy the stack*.

The setup token is in the logs of the `aiopatcher` container, the dashboard runs on `https://<host>:9443`. Data lives
in the `aiopatcher-data` volume. Every deploy pulls the current image (`pull_policy: always`), so to update, simply
redeploy the stack. Firewall: 8443 for the agents, 9443 only internal/VPN. Without the template: use the same
[deploy/docker-compose.yml](deploy/docker-compose.yml) as with Docker Compose under *Stacks → Add stack → Repository*
(Compose path `deploy/docker-compose.yml`) or *Upload*, and load the variables from
[deploy/.env.example](deploy/.env.example) via *Load variables from .env file*.

### Updating AIOPatcher

One command, no setup:

```bash
sudo aiopatcher-update
```

- **Release image** (default): pulls the newest release from ghcr.io. Nothing changes between releases.
- **Built here** (`--build`): fetches the new code (`git pull`) and builds the image while the old container keeps
  running, so every commit of the checked-out branch arrives. The version number follows the latest release tag (exactly
  on `v0.7.0`: `0.7.0`, three commits later: `0.7.0.3`), so it matches the GitHub releases; the agents are offered the
  update as well. Code via `tar` instead of Git: unpack the new version to `/opt/aiopatcher/src` first.

Both then back up the data folder (`/opt/aiopatcher/backups`, the last three), restart and wait until AIOPatcher is
healthy. If the new version does not start, the old image and data are restored automatically. `--check` only shows
whether there is something new; `--force` updates even without anything new. Automatically at night: choose
"Auto-Update" during setup (systemd timer, log: `journalctl -u aiopatcher-update`). To switch between release image and
building it yourself, run the setup again and answer the image question differently.

**Update from the dashboard:** enroll the server host as an agent and allow it there once:

```bash
sudo aiopatcher-agent policy set allowServerUpdate true     # or install.sh … --allow-server-update
```

The update notice then has an **Update now** button. The agent runs exactly `aiopatcher-update` (with backup and
rollback); AIOPatcher is unavailable for a minute or two and the result appears in the job once it is back. Only
installations made with the setup script have `aiopatcher-update`; with your own compose file the notice shows the command.

Installations from before this command: once run `cd /opt/aiopatcher/src && sudo git pull && sudo bash deploy/update.sh`,
after that `aiopatcher-update` is available.

Before every database migration, AIOPatcher itself creates a backup under `/opt/aiopatcher/data/backups`.
The container has a built-in healthcheck (`docker ps` shows `healthy`). The compose file contains, commented
out: **autoheal** (restarts on a persistent "unhealthy"), **Diun** (reports new images, changes nothing,
recommended) and **Watchtower** (updates automatically, only if you really want that).

## Status

v0.2 (everything runs and is tested; the Linux agent, Docker image and real Proxmox/Hetzner/OPNsense APIs have not yet been
tested against real systems, but against mocked APIs and unit tests):

**Basics**
- Own CA, separate listeners (dashboard / agent API with mTLS), SQLite with migrations and a backup before every migration
- Agents for Debian/Ubuntu/Proxmox VE/PBS (apt) and Windows Server/10/11 (Windows Update API, WSUS-capable)
- Job queue per host: start several jobs in a row and they run one after the other, also if one fails. Waiting jobs are
  listed on the host page and can be cancelled one by one. The same job is not queued twice, and a release upgrade only
  starts on a host with nothing else running or waiting
- Jobs (scan, patch, reboot) with live log, result kept even after a reboot; the local `policy.json` takes precedence

**Usage**
- Clear navigation: **Overview · Hosts · Utilization · Security · Auto-patch · Inventory · Reports ·
  Settings**. Related pages live in them as tabs (Security: Vulnerabilities, CVE lookup, Compliance; Auto-patch: Patch plans,
  Rules, Jobs; Inventory: Programs, Network). Settings with a side menu (Operation, Access, Connections).
- **Start page**: one sentence on the state ("All good" / "3 things need you"), below it the to-dos, each with
  one action, host cards with utilization, upcoming maintenance windows and recent jobs
- **Setup wizard**: site → first host → patch plan from a template → notifications; starts on its own at the first login,
  later under *Settings → General*
- **Simple and advanced mode** per user: Simple shows Overview, Hosts, Utilization, Security and Auto-patch
- **Checks** (Settings): server, external services, notifications, integrations, per host agent, backup,
  restorability (PBS verify) and test snapshot, API tokens
- Guides right in the dashboard (Proxmox, Hetzner, OPNsense, all notification channels) and an **API page**
  with all endpoints (OpenAPI under `/api/openapi/v1.json`)
- Dashboard (Mantine, dark/light), German and English (browser language, switchable per user)
- Multi-select, tags with filter, command palette (Ctrl+K), guided first-time setup

**Users**
- Multiple users with roles (Admin, Operator, Viewer), invitation by link, password + TOTP for everyone,
  sessions end immediately on role/password change, emergency access via CLI

**Automatic patching**
- **Reactive patch plans** that start by themselves when something happens (hole actively exploited, CVSS from 9, new
  container image, reboot pending …) and **plans for Docker containers**, see [Auto-patch](#auto-patch)
- **Patch plans** with templates (Homelab weekly, Security daily, Test host first, Proxmox safe): schedule and
  groups in order, hosts by selection, tag, site or "all others"; pause between groups, approval,
  check after every host, **snapshot before patching** (Proxmox API or Hetzner Cloud) and **precondition "backup younger
  than X hours"**
- **Patch freezes** (e.g. around New Year) and **held updates** (package/KB, global, per site or host)

**Security & overview**
- **Security page**: all vulnerabilities across all hosts with source links (NVD, OSV, Debian/Ubuntu, MSRC, KEV, EPSS)
- **CVE mapping** for pending updates (OSV.dev for Debian/Ubuntu, Microsoft MSRC for Windows KBs),
  rated with **CISA KEV** (actively exploited) and **EPSS**; plus **vulnerabilities without an update** in installed packages
  (only KEV or EPSS ≥ 5 %, otherwise the kernel alone would be thousands of entries). Each one says what you can do:
  an update is there, no fix yet (with the distribution's reason, the mitigation recommended by CISA or Ubuntu and
  **accept until an update is available**) or not relevant on Debian. As soon as a fix appears, you get a message. KEV is red
  only where there is a fix; without one it is listed next to it in orange, and the host is compliant once you accept it.
- **CVE lookup** with a **local CVE database** (all CVEs from the NVD data feeds, synced every 2 hours, full-text search
  without any outbound request): look up a CVE number or keyword (vendor, product, package): description and CVSS,
  fixed in which package version per Debian/Ubuntu release (OSV.dev) or by which KB per Windows version
  (Microsoft), KEV/EPSS and which of your own hosts are affected. Also via Ctrl+K and the CVE number.
- **Release notes for pending updates**: the *i* next to a Linux update shows what the new version changes compared
  to the installed one (Debian changelog, via `apt-get changelog` on the host, so Debian, Ubuntu and Proxmox work,
  including the enterprise repo). The agent fetches them automatically for all pending updates (after each scan and
  whenever something is missing); they are stored, so the page of a patch job later shows what was installed and what
  it changed. For Windows updates the *i* opens the KB article at Microsoft.
- **AI summaries** (optional, *Settings → AI*): Claude, ChatGPT or a local model (Ollama, LM Studio, vLLM or any
  OpenAI-compatible API) summarizes the release notes automatically: per package in 1 to 3 sentences and per host as
  "What do these updates bring?". Only package names, versions and changelog texts are sent, no host names or
  addresses; the API key is stored encrypted. Each package version is summarized once for all hosts, packages are
  bundled into requests of 25, short changelogs are shown as they are without the AI, and the settings page shows
  the token usage of the last 30 days, the rate limits of the key and every single request with its tokens. When the
  rate limit is reached, summaries pause until it refills.
- **Program inventory**: dpkg/snap and Windows programs, with available version and links (winget manifest,
  Debian tracker, Launchpad, vendor); on Windows **program updates via winget** (Windows 10/11, Server 2025)
- **Docker containers**: detects newer images in the registry; they are installed by click or through a
  [container plan](#plans-for-docker-containers), never just like that. The agent reports
  its containers every 30 minutes and after every scan, the registry is queried every 6 hours per image (adjustable, see
  *Scan intervals* below); *Check again* in
  the Containers tab queries both right away. A container is up to date when one of the local digests of its image
  (also pulled via other tags) matches the digest of the tag in the registry.
  - **What counts as an update:** a new image that can really be installed from here, i.e. for services of a Compose stack
    whose file is on the host, for single containers (`docker run`), running or stopped, and for
    [stacks of a connected Portainer](#portainer-stacks). An app with its own
    [update script](#container-update-recipes-mailcow--co) counts once, and only if there is a new version. The overview,
    the hosts list, the Containers tab, *Update all*, notifications and plans all use this one rule.
  - **Single containers** are recreated with the same settings (ports, volumes, networks, variables, limits …) on the new
    image. The old container is kept until the new one runs; if it does not come up, the old one is put back. Files
    changed inside the container outside of volumes are lost, as with any recreation. Left alone, with the reason next to
    them: containers started with `--rm`, pinned to a digest, whose network other containers use, AIOPatcher
    itself, and those managed by another tool (a Portainer that is not connected, Kubernetes, Swarm …).
  - <a id="portainer-stacks"></a>**Portainer stacks:** if Portainer is connected under *Settings → Integrations*, AIOPatcher
    recognizes which containers of a host belong to which stack there and has Portainer redeploy it: *Update stack* in the
    Containers tab and under *Inventory → Stacks*, or a [container plan](#plans-for-docker-containers). Portainer only
    updates whole stacks, which also starts their stopped containers; stacks from Git get the latest state of the
    repository. Stacks that contain AIOPatcher or Portainer itself and stacks stopped in Portainer are not counted, the
    reason is next to them.
  - **Inventory → Stacks** lists the stacks of all servers: pick a server, search, filter (active, stopped, updates, clean up)
    and expand a stack to see its containers. The Containers tab of a host shows the same list.
  - **Clean up:** containers whose Compose file is gone or whose service is no longer in it are listed separately at the end
    of the list. They are not updates. With [container management](docs/CONTAINER-MANAGEMENT.md) allowed on the host, they
    can be deleted there; volumes only if you tick the box. Stacks, containers or whole servers you want to keep can be
    protected from deletion.
  - **Status:** running, stopped (with exit code), restarting or unhealthy, also for stopped containers. A notification
    (*Container stopped or unhealthy*) is sent when a running container stops or its health check turns unhealthy;
    a clean exit (code 0) without a restart policy (one-off jobs) is not reported.
  - **Vulnerabilities:** the agent reads the package list of each image from one of its containers (`docker cp` of
    `/etc/os-release` and the dpkg/apk database into a temporary folder; nothing runs inside the container). The server
    matches it with OSV like the packages of a host and shows relevant vulnerabilities (KEV or EPSS of 5 % or more) per
    container. Supported: Debian, Ubuntu and Alpine based images; language packages (npm, pip, Go, Java) are not covered.
    New KEV findings are reported like on hosts: as an alarm when a newer image is available, otherwise once as a warning. A vulnerability that is only in stopped containers cannot be attacked right
    now: it does not count under *Security*, sends no notification and is shown separately.
  - **Self-built images** (Compose with `build:`): the agent reads `docker compose config` and the `FROM` lines of the
    Dockerfile; the server checks the base image of the last stage against the registry (*New base image*), and *Rebuild*
    runs `docker compose build --pull` and recreates the service. Images without a registry and without Compose build
    information are shown as *built locally* and not checked.
- **Notifications**: ntfy, email, Discord, Slack, Telegram, webhook (HMAC-signed)
- **Reports**: compliance per site and period, CSV and print/PDF
- **IPAM light**: subnets, usage, next free address, conflicts; addresses from agents, OPNsense ARP and manual entries
- **OPNsense**: firmware status, update notice, update by click
- **Proxmox Backup Server** (*Inventory → Backups*, read-only API token with role `Audit`, format
  `user@realm!token-id:secret`): datastore usage with estimated full date and garbage collection, failed tasks of the
  last 7 days (backup, verify, prune, GC, sync), and per VM, container or host the age of the newest backup and whether
  it was verified. Checked every 15 minutes; the notification *Backup problem* reports new failed tasks, datastores at
  90 % or unavailable, and backups older than 48 hours. The PBS host itself is patched by the normal agent.
- **Proxmox VE backup jobs** (*Inventory → Backups*): the backup jobs from Datacenter → Backup with schedule, target,
  guests (all / except / list / pool) and next run. With the switch *Check backup jobs* (off by default) also guests
  without any backup job and failed backup runs of the last 7 days, reported as *Backup problem*.

**Operations**
- Docker image with built-in healthcheck, notice in the dashboard when a new AIOPatcher version is available
- **API tokens** (Viewer/Operator) for scripts, e.g. `curl -H "Authorization: Bearer aiop_…" …/api/overview`
- **Agent self-update**: signed (release key or the server's key), self-test before the swap, automatic
  rollback if the new version crashes; **automatic renewal** of the agent certificates
- CI (build, tests) and release workflow (Docker image to ghcr.io, signed agents on the GitHub release)

## Supported systems

| System | Agent |
|---|---|
| Ubuntu 18.04–26.04, Debian 10–13, Proxmox VE/PBS (x64, arm64) | regular agent (all modules) |
| Windows Server 2012 – 2025, Windows 10/11 (x64) | regular agent (all modules); 2012/2012 R2 need the VC++ 2015-2019 package |
| Ubuntu 16.04, Debian 9 (old glibc/OpenSSL) | **Lite agent** (Python 3.5+) |
| Windows Server 2008 R2 SP1, Windows 7 SP1 | **Lite agent** (PowerShell 5.1 and .NET Framework 4.8) |

The install commands pick the Lite agent automatically (to force it: `--lite` or `-Lite`). It only does the
essentials: system data, scanning and installing updates, reboots, certificate renewal, monitoring clients (Wazuh, Checkmk). No self-update (update via the
install command), no programs, containers or compliance. It is a pull agent like the full one.

- **Linux:** Python 3.5+ and `openssl` are preinstalled on Ubuntu 16.04/Debian 9. Service `aiopatcher-agent`
  as with the regular agent.
- **Windows 2008 R2:** install WMF 5.1 and .NET Framework 4.8 first (the command checks this and gives the links).
  It enables TLS 1.2 in SChannel itself. A reboot may be needed afterwards; then run the command again.
  Instead of a service, a scheduled task "AIOPatcherAgent" runs (SYSTEM, at system startup, restart after a crash),
  log under `C:\ProgramData\AIOPatcher\Agent\agent-lite.log`. Server 2008 without R2 is not supported.

## Installing the agent on Linux

In the dashboard under *Hosts → Add host*, pick the site and paste the displayed command into the host's
shell (Debian, Ubuntu, Proxmox VE/PBS; x64 and arm64). It

1. downloads the CA from the server and compares it with the fingerprint from the command,
2. downloads `install.sh` and the agent only through this CA and checks the SHA-256 checksum,
3. installs `/usr/local/bin/aiopatcher-agent`, registers the host and sets up the systemd service `aiopatcher-agent`,
4. checks that everything runs: a self-test before starting (registration, certificate, connection to the server), then for up to 90 s
   whether the service runs stably and reports to the server. If it crashes, the script shows the last log lines.

Requirements on the host: `curl`, outbound HTTPS to the server's agent port.

```bash
systemctl status aiopatcher-agent
```

```bash
journalctl -u aiopatcher-agent -f
```

**Update:** automatic (see [Agent updates](#agent-updates)) or run the same command again. If the host is
registered with this server, only the program is replaced.
**New server (freshly set up instance):** simply run the install command from the new dashboard. The
script recognizes from the CA that it is a different server and registers the host again (new key, new
certificate, new CA). The local `policy.json` is kept; a pending job response to the old server is discarded.
Against the same server, `--force` forces a new registration.
**Self-test by hand:** `sudo aiopatcher-agent selftest`
**Remove:** `install.sh --uninstall` (with `--purge` also deletes certificates and policy); then delete the host in the dashboard.

## Installing the agent on Windows

Windows Server 2019/2022/2025 and Windows 10/11 (64-bit). In the dashboard under *Add host*, copy the Windows block
and paste it into **Windows PowerShell as Administrator**. It

1. downloads `install.ps1` and runs it only if its SHA-256 matches the value in the command,
2. checks the CA against the fingerprint and downloads the agent only through this CA (checked per connection),
3. installs to `C:\Program Files\AIOPatcher\`, registers the host (data in `C:\ProgramData\AIOPatcher\Agent\`,
   readable only by SYSTEM and Administrators) and sets up the service `AIOPatcherAgent` (delayed auto-start,
   restart on failure),
4. checks, as on Linux, via self-test and for up to 90 s after the start whether the service runs stably and reports
   to the server. On a crash it shows the matching entries from Event Viewer.

Logs: Event Viewer → Windows Logs → Application, source `AIOPatcherAgent`.
Update: automatic (see [Agent updates](#agent-updates)) or run the same command again. New server: run the
command from the new dashboard; the host is registered again automatically (as on Linux; `-Force` forces
it against the same server). Remove: `install.ps1 -Uninstall` (with `-Purge` including the registration).

By default, Windows also installs updates on its own. For hosts that AIOPatcher should patch, set the GPO
"Configure Automatic Updates" to "Auto download and notify for install"; the dashboard shows a notice
as long as that is not the case.

## Broken package sources (apt)

A single third-party source that no longer exists (e.g. NodeSource `node_18.x`: 404, "no longer has a Release file")
makes `apt-get update` end with an error. AIOPatcher handles this as follows:

- **Pre-check:** every scan evaluates `apt-get update`. Sources that cannot be loaded are listed on the host page, with the file and
  whether they are permanently broken (404) or probably only temporarily unavailable (DNS, timeout).
- **Patching anyway:** if the remaining sources loaded, the agent patches with a warning in the log and in the result. It only aborts
  on a lock, an interrupted dpkg, an unknown error, or if no source at all can be loaded.
- **Automatic repair:** before patching, the agent moves permanently broken third-party sources to
  `/etc/apt/aiopatcher-disabled/` and reloads the lists. Only files in `/etc/apt/sources.list.d` in which *all*
  entries are broken; never sources from Debian, Ubuntu or Proxmox. To undo: `mv` the backup (listed in the job log).
  To turn off: the *Disable broken package sources* switch, or per host `aiopatcher-agent policy set allowSourceFixes false`.

## Remove old kernels (apt)

Every kernel update leaves the replaced kernel installed. It is never booted again, but it stays in the inventory, so
the Security page keeps counting its vulnerabilities and `/boot` slowly fills up. *Remove old kernels* cleans this up
as part of a patch job:

- **Where:** the *Install updates* menu on a host page and on the host list, and per group in a patch plan
  (*Auto-patch → Plans*). Off by default — it is a change to the system, so it only runs when you ask for it.
- **In addition**, every host must allow it itself: `sudo aiopatcher-agent policy set allowSystemChanges true`.
  Without it the updates are installed as usual and the job log says why the kernels stayed.
- **What is removed:** after the updates, the `linux-image`, `linux-headers`, `linux-modules`, `linux-tools` and
  `linux-buildinfo` packages of the old versions, as well as `proxmox-kernel`/`proxmox-headers` and
  `pve-kernel`/`pve-headers`. The running kernel (`uname -r`) and the newest installed one always stay, and meta
  packages such as `linux-image-generic` or `proxmox-kernel-6.8` are never touched.
- **Safety net:** the agent does not run `apt-get autoremove`; it picks the packages itself and simulates the removal
  first. If apt would take anything else with it, or install something, nothing is removed and the reason is in the
  job log. On a host that uses someone else's kernel (an LXC container) nothing is removed either.
- **In the log:** which kernels and packages went, and how much space that freed.

## Utilization (CPU, RAM, storage)

The *Utilization* page and the *Utilization* tab on every host page:

- **Hosts with an agent:** every 5 minutes CPU (average since the last measurement), RAM, swap, load and every disk
  (real file systems, without tmpfs/overlay and without the volumes of the Proxmox guests). On Docker hosts, additionally CPU and
  RAM per container. History of 24 hours or 7 days, after that it is deleted. Yellow from 75 %, red from 90 %.
- **Proxmox (through the integration, without an agent):** nodes, storages and all VMs and LXC containers with CPU, RAM and
  (for LXC) disk usage, live every 30 seconds. Guests without an agent are marked "not enrolled", enrolled ones
  link to their host page. For VMs, Proxmox only reports the disk size, not the usage; with an agent, the usage is on the
  host page. The integration's permissions already cover this (`VM.Audit`, `Sys.Audit`, `Datastore.Audit`).
- To turn off: the *Collect utilization* switch; per host the `metrics` module (host → *Agent & modules*).

## Checking services after a reboot

Is everything running again after a reboot? AIOPatcher compares running services and containers before and after every reboot,
whether it came from a patch job, from the dashboard or was done by hand:

- **Before:** the agent reports what is running every 30 minutes and right before every reboot job or patch job with a reboot
  (module `services`, names only).
- **After:** 5 minutes after system startup (time for slow services), the server asks again and compares. Whatever
  ran before and does not now is shown in red on the host page and is sent as the notification *Services missing after reboot*.
  If a service comes up later after all, it disappears from the list. If everything runs, the host page shows
  "Reboot checked: everything is running again" for one day.
- **What counts:** Linux: running systemd services that are enabled (`enabled`); failed ones are marked. Windows:
  running services with startup type *Automatic*, without delayed start, trigger start and user services (they start or
  stop on their own and would only cause false alarms). Docker: running containers; containers without a restart policy are marked,
  because they never start on their own after a reboot.
- Removed on purpose? *Dismiss* on the host page. To turn off: the *Check services after reboot* switch.

## Auto-patch

Under *Auto-patch → Patch plans*. A plan defines **when** patching happens (weekdays, start time, maintenance window)
and **in which order**: groups run one after another; the next one only starts when the previous one is finished and
all its hosts have reported back. Each host is in at most one scheduled plan for its operating system; hosts without a
plan are not patched automatically, and the start page reminds you of that. [Container plans](#plans-for-docker-containers)
and [reactive plans](#reactive-plans) come on top of it.

- **Templates** prefill the plan: *Homelab weekly* (Sundays 3–7 am, everything, reboot allowed), *Security
  daily* (at night 2–4 am, security updates only, no reboot), *Test host first* (hosts with the tag `test`, 1 hour
  pause, then the rest; stops on errors), *Proxmox safe* (VMs/LXC with snapshot and backup check, the
  Proxmox host last and only after approval).
- **Who belongs to it**: selected hosts, hosts with a tag and/or a site, or "All other hosts" (only one
  group in total; new hosts are added automatically). Selected hosts take precedence over rules; a host that is selected in a
  plan leaves other plans. On the host page and in the host list: *Change plan* / *Patch plans*.
- **How**: scope (security only / all), reboot allowed, approval before the group, snapshot, backup check, pause afterwards,
  on errors stop immediately or finish the group.
- At most one run starts per window. Hosts that have nothing to install according to a fresh scan (24 hours)
  are skipped without a job; a pending reboot is done if it is allowed.
- If a host is offline during the window, its job is discarded at the end of the window. Outside the window, no new
  group starts; the run stops and can be resumed. *Run now* starts a plan immediately.
- Windows may span midnight and belong to the day they start on. Daylight saving time is taken into account. Times
  are in the server's time zone (`TZ` in the container).
- The local `policy.json` still takes precedence.
- **Migration**: the former per-host auto-patch is turned into plans on the first start (one per identical schedule, scope and reboot setting);
  former runbooks are now patch plans. Old addresses (`/runbooks`, `/jobs`, `/rules` …) redirect.

### Plans for Docker containers

Choose *Docker containers* under *What to update*. The plan then pulls the new image for every matching container, from a
Compose stack or started on its own, and recreates it, with the same groups, approval, snapshot and backup check as any other plan.

- **Which containers:** by default all with a new image. *Only these* and *Never these* narrow it down by container name,
  image or stack, with `*` as wildcard (`immich`, `*postgres*`). The *Containers weekly* template leaves databases out,
  because a new major version often needs a migration by hand.
- **Apps with an update script:** switch on *Also apps with an update script* in a group, and the plan also runs the
  [update recipe](#container-update-recipes-mailcow--co) of apps such as mailcow, but only if there is a new version. Off by
  default, because the whole app restarts. The patterns above apply to such an app as a whole (`mailcow` or the stack name),
  so leaving out `*mariadb*` does not hold back mailcow. At most one app per host and run.
- **Portainer stacks:** switch on *Also Portainer stacks* in a group (already on in new plans, off in plans from before
  0.25). Portainer redeploys the [whole stack](#portainer-stacks), so *Never these* works differently here: if an excluded
  container of the stack has a new image too, or that cannot be checked, the stack stays as it is and the run names the
  container. The waiting time of a reactive plan applies to all new images of the stack. On each host the stacks come first,
  one after the other, then the agent updates the rest. No stack starts after the maintenance window has ended.
- **Not included:** leftovers of old stacks, single containers that cannot be recreated safely, stacks of a Portainer that is
  not connected, stacks stopped in Portainer and those containing AIOPatcher or Portainer itself (the run names them with
  the reason).
- A host can be in one scheduled container plan in addition to its patch plan.
- Needs the *Program and container updates* switch (off by default) and `allowAppUpdates` in the host's `policy.json`
  (the latter not for Portainer stacks: there Portainer does the work, not the agent).

### Reactive plans

Choose *On events* under *When to start*. Instead of waiting for a weekday, the plan starts as soon as one of its
triggers applies, and only for the affected hosts (or containers).

| Trigger | Operating system | Containers |
|---|---|---|
| Actively exploited (CISA KEV), also limited to ransomware campaigns | ✓ | ✓ |
| CVSS from a value you choose (preset 9) | ✓ | ✓ |
| EPSS from a percentage you choose (preset 50 %) | ✓ | ✓ |
| Maintenance window missed because the host was offline | ✓ | ✓ |
| New security update / update for specific packages or KB numbers | ✓ | |
| Number of open security updates / update open for too many days | ✓ | |
| Reboot pending | ✓ | |
| New image / container unhealthy or restarting and a new image is available | | ✓ |
| New version of an app with an update script, e.g. mailcow (needs a group that runs such scripts) | | ✓ |

- **When it may start:** at any time or only within a time window, optionally after a waiting time (e.g. 24 hours for new
  images). Several events within about 5 minutes end up in one run; offline hosts follow once they are back.
- **No loops:** every event triggers once per host, and the same host is not patched again by this plan before the
  *interval per host* (default 12 hours) is over.
- **What already applies** when you save counts as known and starts nothing, unless you switch on *Start for these right
  away as well*. The editor shows these hosts beforehand.
- **Patch freezes** are respected unless the plan is allowed to ignore them. *Automatic patching* stays the emergency
  stop for reactive plans, too.
- A run installs everything in the group's scope, not only the update that triggered it. The run page shows what
  triggered it; there is a separate notification event for it.
- For images, only holes that are exploited or have an EPSS of at least 5 % are known. Whether the new image really closes
  them shows after the update.

**The host's own automatic updates:** if the host also installs updates on its own (unattended-upgrades or Windows
Update), the host page shows it. With *Turn off* (host page → Overview or Settings, Patch plan card), only AIOPatcher patches from then on; *Turn on*
reverts it:

- Linux: the agent writes `/etc/apt/apt.conf.d/99aiopatcher-auto-upgrades` with `APT::Periodic::Unattended-Upgrade "0"`
  (overrides `20auto-upgrades`). Delete the file = back to the distribution's setting.
- Windows: policy *download, install manually* (`AUOptions` 3 under
  `HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU`); turning it back on removes the values. A domain GPO
  takes precedence.
- Switch *Control hosts' automatic updates*; lock per host with `aiopatcher-agent policy set allowAutoUpdateChanges false`.

## Sign-in via SSO (Keycloak & co.)

Under *Settings → Sign-in (SSO)* you can connect an identity provider via OpenID Connect: Keycloak,
Authentik, Entra ID, Google, Authelia, Zitadel … The role (Admin, Operator, Viewer) comes from the provider's groups
**at every login**. If several groups match, the highest role wins; without a matching group, the login is
rejected (or a default role is assigned).

- **Linking:** at the first SSO login, an existing local user with the same username is linked.
  Password and TOTP then remain as emergency access.
- **New users:** unknown users with a matching group automatically get an account (SSO only, without a password).
  Both can be turned off. The user list shows linked accounts; the link can be removed there.

**Keycloak in brief:**

1. Create a client: client ID `aiopatcher`, *Client authentication* on, *Standard flow* on, redirect URI
   `https://patch.example.com:9443/signin-oidc` (shown in the SSO settings).
2. *Client scopes → aiopatcher-dedicated → Add mapper → Group Membership*: name `groups`, Token Claim Name `groups`,
   *Full group path* does not matter (`/admins` and `admins` are both recognized), add to ID token and userinfo.
3. In AIOPatcher: issuer URL `https://sso.example.com/realms/<realm>`, client ID, client secret (from the
   *Credentials* tab), map groups, e.g. `aiopatcher-admins` → Admin, `aiopatcher-ops` → Operator.

Realm roles work instead of groups too: claim `realm_access.roles`. If Keycloak has a self-signed certificate,
enter its SHA-256 fingerprint under *Advanced*. SAML is not supported (yet); Keycloak and most
other providers speak OpenID Connect.

## Passkeys

Local accounts can sign in with a **passkey** instead of password and code: fingerprint, face recognition, device
PIN or a password manager (Bitwarden, 1Password, iCloud Keychain, Google Password Manager …). Add one under
**My account → Passkeys**; the sign-in page then shows **Sign in with a passkey**. Password and code stay as a
fallback, and you can add several passkeys (e.g. laptop and phone) and remove them again.

- **A passkey belongs to the name you opened the dashboard with.** One created at `patch.example.com` does not
  work at `patch.lan:9443`; add a separate passkey for each name you use.
- **Name and trusted certificate required:** browsers only offer passkeys when the dashboard is opened by name (not
  by IP address) over https with a certificate they trust, i.e. through your reverse proxy with Let's Encrypt, or
  directly on port 9443 after importing the AIOPatcher CA on the device. With a certificate warning or via an IP
  address the account page explains why passkeys are not available.
- **SSO-only accounts** get no passkeys (their role comes from the identity provider at every login).
- **Lost device:** an admin invites the user again under *Users*; this also removes all of the user's passkeys.

## Hosts outside (cloud) through your own reverse proxy

The server runs internally (e.g. `10.0.0.5`). Hosts in the network or on VPN connect directly. Hosts outside go through
a public address of your own reverse proxy (nginx, Caddy, Nginx Proxy Manager, Traefik, Cloudflare Tunnel)
to the proxy port 8080 (LAN only). Set it up in the dashboard under **Settings → Public access** (wizard with
ready-made configurations and a test). Requests are signed, responses from the server are signed and secrets are encrypted for
the agent only, so this also works behind Cloudflare. Agents try the internal address first and fall back
to the public one automatically. Details: [docs/REVERSE-PROXY.md](docs/REVERSE-PROXY.md#agents-from-outside-through-your-own-reverse-proxy).

## Reverse proxy (Traefik, nginx, Nginx Proxy Manager)

The dashboard can run behind a reverse proxy (port 443, Let's Encrypt certificate); the agents stay directly on 8443.
Guide: [docs/REVERSE-PROXY.md](docs/REVERSE-PROXY.md), ready-made Traefik example:
[deploy/docker-compose.traefik.yml](deploy/docker-compose.traefik.yml). Important: add the proxy to `AIOPatcher__TrustedProxies`.
The Checks page (Settings) shows whether this is right.

## Features & security

Under *Settings → Features & security*, an admin decides what AIOPatcher is allowed to do at all. The server enforces
every switch itself, also for API tokens and patch plans; hidden buttons are only a convenience.

| Switch | Default | Effect when off |
|---|---|---|
| Automatic patching | on | **Emergency stop**: patch plans do not start and running ones stop, waiting auto jobs stay queued. Manual jobs continue. |
| Install updates | on | Patch jobs are rejected, AIOPatcher only displays. |
| Reboots | on | Reboot jobs are rejected, patches run without a reboot. |
| Program and container updates | **off** | Program and container updates are rejected, container plans do not start. |
| Agent self-update | on | Agents are not offered any updates. |
| Legacy agent check-in | on | Agents from before the pull protocol are rejected (only turn off once all of them are updated). |
| Control hosts' automatic updates | on | No turning unattended-upgrades or Windows Update off/on from the dashboard. |
| Collect utilization | on | No host metrics, no Proxmox overview. |
| Check services after reboot | on | No before/after comparison of reboots, no list of running services. |
| Disable broken package sources | on | Permanently broken third-party sources stay where they are; patching still happens, with a warning. |
| Test snapshots | on | No test snapshot on the Checks page (Settings). |
| Roll back to a snapshot | **off** | A machine cannot be reset to a snapshot from the dashboard (taking and deleting snapshots still works). |
| OPNsense firmware update by click | **off** | Firmware updates only in OPNsense itself. |
| API tokens | on | Every token is rejected (stays stored). |
| CVE lookup, Container checks, Version check | on | No connections to the respective services. |
| Compliance checks | **off** | Agents do not report firewall, SSH/RDP and users. |
| Manage firewalls | **off** | Rule sets cannot be rolled out. |
| Fix SSH/RDP | **off** | Recommendations cannot be applied by click. |
| Manage users | **off** | No locking, admin rights, passwords or SSH keys via the dashboard. |
| Check backup jobs | **off** | Proxmox VE backup jobs are only shown; guests without a job and failed runs are not checked or reported. |
| Manage monitoring clients | **off** | Wazuh and Checkmk clients cannot be installed, pointed to a new target or uninstalled (their state is still shown). |

Every change ends up in the audit log. Changing switches only works with a browser login as admin, not with an API token.
Anything that should never be turned on, you lock on the server, e.g. in the `.env` next to the `docker-compose.yml`:

```bash
AIOPATCHER_LOCKED_FEATURES=AppUpdates,OpnsenseUpdates
```

(For installations via `setup.sh`, `AIOPatcher__LockedFeatures: "AppUpdates,OpnsenseUpdates"` goes directly into
the `docker-compose.yml` instead.)

Locked features are off and cannot be turned on in the dashboard, not even by an admin.

## Pull agent and modules

The agent is a pure **pull agent**: it asks the server for tasks (`GET /agent/v2/poll`) and only sends data as a
response to exactly one task (log lines and result). It sends nothing unasked, not even inventory. The server
decides which data it needs when, e.g. system data every 15 minutes, containers every 30 minutes, utilization every
5 minutes and updates, programs and compliance every 6 hours, right after an installation.

**Scan intervals:** How often agents look for updates (default every 6 hours) and how often the server asks the registry
for new container images (default every 6 hours per image) is set under **Settings → General → Scan intervals**:
every 1, 2, 3, 6, 12 or 24 hours. A host can use a different value under **Host → Settings → Scan interval**, e.g. every
hour for a Docker host. If an image runs on several hosts, the shortest interval applies. After an installation or a
reboot the agent scans again right away anyway.

Every function is a **module** with fixed actions. The agent rejects any other task:

| Module | Actions |
|---|---|
| `system` | `describe`: OS, IPs, reboot required, modules, result of the last self-update |
| `updates` | `scan`, `install`, `reboot` (apt or Windows Update), `change` (own automatic updates on/off), `changelog` (release notes of pending apt updates, read-only), `cleanup` (apt: remove what the old release left behind and the old kernels; needs `allowSystemChanges`) |
| `software` | `inventory`, `appupdate` (winget) |
| `docker` | `inventory` (all containers with status), `packages` (package list of an image for the CVE check), `appupdate` (move a container to a new image or rebuild it), `recipe` (run an app's own update script, see [update recipes](#container-update-recipes-mailcow--co)) |
| `services` | `list`: running autostart services and containers (before/after reboot comparison) |
| `metrics` | `sample`: CPU, RAM, disks, container utilization |
| `firewall`, `remoteaccess` | `status`, `change` |
| `users` | `list`, `change` |
| `agent` | `update` (self-update), `renew` (client certificate) |
| `monitoring` | `status` (installed Wazuh/Checkmk clients), `change` (install, point to a target, uninstall) |
| `release` | `check`: how ready the host is for the next distribution release (read-only) · `preview`: dry run of that upgrade — computes it with the sources of the new release in `/var/tmp` and touches nothing (Debian) · `upgrade`: run that release upgrade (Debian/Ubuntu; needs `allowReleaseUpgrade`, see [Local policy](#local-policy-on-the-host)) |
| `serverupdate` | `update`: run `aiopatcher-update` on the host running the AIOPatcher server (only where the setup installed it) |

Modules can be turned off **per host** in the dashboard (host → *Agent & modules*). The server then no longer assigns
tasks for them. On the host itself, `policy.json` locks modules for good:

```bash
sudo aiopatcher-agent policy set disabledModules docker,users
```

`system` and `agent` cannot be turned off.

**Transition:** agents from before the pull protocol keep checking in as before and update themselves via self-update. The
Checks page (Settings) shows which ones are still old. After that, turn off "Legacy agent check-in" under *Features & security*.

## Agent updates

When the server has a newer agent version, the agents update themselves as soon as they have nothing to do:

1. **Check the signature.** The image ships release signatures (GitHub release or your own build with a key, see
   [SERVER-SETUP](docs/SERVER-SETUP.md#signing-agent-updates-own-builds)). If they are missing, the server signs itself; it
   creates the key for this next to the CA on first start (`ca/update-signing.key`), and the agents remember it at their
   first check-in. Agents with a built-in release key only accept release signatures.
2. **Self-test.** The new version starts once with `selftest`: does it run here, can it read the registration, reach
   the server, does it report the expected version? If not, the old version stays and the dashboard shows the reason.
3. **Swap with backup.** The old version is backed up as `.bak`, the agent restarts.
4. **Rollback.** A watchdog outside the agent (systemd timer or PowerShell) checks after 5 minutes whether the new
   version has reported to the server. If not (crashed, hanging), it restores the backup and restarts the service.

Failed updates appear on the host page and as a notification ("Agent update failed"). The version
is not offered to the host again until you click *Update now* there.

**How fast:** By default a new version is offered every 6 hours. Under **Settings → General → Scan and update
intervals** → *Roll out agent updates* choose 15 minutes up to 24 hours. Right away: *Update now* on a host page, or
*Update agents (n)* on the Hosts page for all outdated agents at once (agents that cannot update themselves, e.g. lite
agents, are skipped and the host page shows why).

**Trade-off with the server key:** whoever takes over the AIOPatcher server can use it to push their own code to all hosts
whose agent has no release key. For particularly important hosts (Proxmox host, OPNsense), set
`"trustServerUpdates": false` in `policy.json` and update them there via the install command, or build agents with your own
release key. To turn it off completely: *Features & security → Agent self-update*.

## Compliance (firewall, SSH/RDP, users)

Under *Compliance* (and per host in the *Compliance* tab), AIOPatcher shows for every host:

- **Firewall**: on/off and rules. Detected are ufw, firewalld, nftables/iptables, the Proxmox firewall and the
  Windows Firewall. AIOPatcher can manage ufw and the Windows Firewall.
- **SSH/Remote Desktop**: effective OpenSSH configuration (`sshd -T`) or RDP settings with recommendations
  (root only with a key, no password login, NLA, TLS …).
- **Users**: local accounts with status, admin rights (sudo/wheel or Administrators), root or the built-in
  Administrator, password status, SSH keys and last login.

Everything is off by default. Reading needs the *Compliance checks* switch, each kind of change its own switch
(*Manage firewalls*, *Fix SSH/RDP*, *Manage users*) and the Admin role. **In addition**, every host must
allow changes itself, otherwise the agent refuses:

```bash
sudo aiopatcher-agent policy set allowSystemChanges true
```

Or right at installation: `install.sh … --allow-system-changes` or `install.ps1 … -AllowSystemChanges`.

**Firewall rule sets** (*Compliance → Firewall rule sets*) describe the complete firewall: on/off, default for
inbound/outbound and rules such as "443/tcp from anywhere" or "everything from 10.99.0.0/24". Every change creates a new
version; any older version can be rolled out again. When rolling out:

1. the agent checks the rules itself once more (only ports, IPs/networks, fixed actions, no commands from the server),
2. backs up the current state (ufw files or `netsh advfirewall export`) and, the first time, additionally the
   **original** (restorable by click),
3. applies the rules: ufw is rebuilt completely; on Windows, AIOPatcher manages the rule group
   "AIOPatcher", and with *exclusive* it disables all other inbound rules (without deleting them),
4. checks whether it can still reach the server. If not, it restores the old state immediately. A watchdog
   outside the agent does the same after 3 minutes in case the agent crashes along the way.

The agent connects outbound and therefore cannot check whether *you* can still get in via SSH/RDP. The dashboard
warns when a rule set does not allow port 22 or 3389. On Proxmox hosts, AIOPatcher does not manage a firewall
(ufw would clash with the Proxmox firewall).

**SSH/RDP**: recommendations are applied via a separate file `/etc/ssh/sshd_config.d/00-aiopatcher.conf`, checked beforehand with
`sshd -t`; open sessions stay connected. *Revert* removes them again. Password login can
only be turned off if an admin has an SSH key. RDP values are stored in the registry; the agent remembers the original values
for reverting. AIOPatcher does not touch values set by Group Policy.

**Users**: lock/unlock, grant/revoke admin rights, set a password, add/remove SSH keys
(Linux). The agent does not lock the last admin who can log in. root is only locked by password
(keys, cron jobs and `su` from sudo remain). Passwords are stored on the server only in encrypted form until they are handed
to the agent, never appear in the log or audit log, and are deleted even for cancelled or rejected jobs.

## Monitoring clients (Wazuh, Checkmk)

AIOPatcher manages the **clients** of Wazuh and Checkmk on the hosts: install and update them, show their state,
point them to a manager or site, and uninstall them. It does not manage the Wazuh manager, the Checkmk site or their
dashboards.

**Targets** (*Settings → Integrations → Monitoring targets*): one Wazuh manager and one Checkmk site per site of
AIOPatcher, or one for all hosts without their own target.

- **Wazuh:** manager address, port, protocol, agent groups and the manager version. Enrollment is either *Enroll
  again* (new agent ID, optional enrollment password) or *Keys copied* (you copied `client.keys` to the new manager;
  only the address changes).
- **Checkmk:** site URL (e.g. `https://cmk.example.com/mysite`), site version, agent receiver port, registration user
  and password. For legacy agents without a controller, the IPs of the site (`only_from`).

**Inventory → Monitoring** lists every host with a client or a target: *matches*, *other target*, *outdated*,
*disconnected* or *not installed*. Actions run per host or for all affected hosts; *Test on … first* starts a single
host, then the rest. A client that loses its connection triggers the notification *Monitoring client disconnected*.

What the agent detects and changes:

| Client | Detection | Point to the target |
|---|---|---|
| Wazuh 3.x/4.x | `ossec.conf` with `<client><server><address>` | Set address, port, protocol. *Enroll again*: empty `client.keys`, set `<enrollment>` (4.x) or run `agent-auth` (3.x). Restart, wait up to 5 minutes for "connected". |
| Wazuh 5 | `<agent><manager><endpoint>` | Set the endpoint (*Keys copied* only; token enrollment is not supported yet). |
| OSSEC / Wazuh before 3.0 | `<server-ip>` / `<server-hostname>` | Set the value, `agent-auth`. |
| Checkmk 2.1+ with agent controller | `cmk-agent-ctl status` | `cmk-agent-ctl register` with the new site, then remove the old registrations. The host must exist in the site. |
| Checkmk legacy (xinetd, Windows without controller) | `only_from` in xinetd or `check_mk.user.yml` | Set `only_from` to the site IPs. Whether the site can query the agent cannot be checked from the host. |
| Checkmk 1.x on Windows (`check_mk.ini`) | shown only | Update the client first. |

Before every change the agent backs up the configuration (`monitoring-backup` in its data folder). If the client
does not connect afterwards, it restores the previous state. Uninstalling also keeps a backup, so a reinstall can
reuse the identity; the host stays listed in the manager or site until you remove it there.

**Packages** come from the AIOPatcher server, which downloads them once and hands them to the agents over their
own connection (hosts need no internet access):

- **Wazuh:** `packages.wazuh.com` in exactly the manager version (`.deb` for amd64/arm64, `.msi`), checked
  against Wazuh's SHA-512 checksum; the MSI must be signed by Wazuh. Only 4.x so far (the 5.x package source is not
  official yet). On Linux, `wazuh-agent` is held (`apt-mark hold`) so normal patching does not lift it above the
  manager version; *Update* installs the target version.
- **Checkmk:** the agent package of the site (`/check_mk/agents/`), so the version matches the site. Windows versions
  the site's agent no longer supports (2.2: before Server 2012, 2.3 and later: before Server 2016) need a
  *legacy package URL* in the target, e.g. the MSI of a 2.1 agent.

Everything is off by default: the switch *Manage monitoring clients*, the Admin role, and **every host must allow it**:

```bash
sudo aiopatcher-agent policy set allowMonitoringChanges true
```

Or right at installation: `install.sh … --allow-monitoring-changes` or `install.ps1 … -AllowMonitoringChanges` (also for lite agents). *Add host* adds these options to the command automatically when the matching features are on (switches in the dialog).

Lite agents have no `policy set` command: add `"allowMonitoringChanges": true` to their `policy.json` instead. Reading the state works without that. During registration, the Checkmk password briefly appears in the host's process
list (`cmk-agent-ctl` only reads it from the command line or interactively).

## Container update recipes (mailcow & co.)

Normally *Update* on a container pulls the new image and recreates only that service (`docker compose pull` and
`up -d`). Some apps must not be updated that way: they ship their own update script that also updates code,
configuration and all containers together. For those, AIOPatcher has **update recipes**. When the agent recognizes
such an app, the recipe takes precedence: the stack in the Containers tab shows its version and the
button **Update via mailcow update.sh**, and pulling single containers of that project is refused.

Recipes shipped so far:

| App | Detected by | Runs |
|---|---|---|
| mailcow: dockerized | compose folder with `mailcow.conf`, `update.sh`, `generate_config.sh` and a `ghcr.io/mailcow/*` image | `./update.sh --force` (no questions; see the [mailcow docs](https://docs.mailcow.email/maintenance/update/)) |

The agent runs the script in the compose folder as root, shows its output live in the job, and afterwards checks that
every container of the project that was running before runs again (otherwise the job fails and shows the last log
lines of the affected containers). mailcow restarts the whole stack, so mail is unavailable for a few minutes; back up
at least the database before major mailcow updates.

**New versions:** once recipes are allowed on the host, the agent checks every 6 hours whether there is a new release and
shows the installed and the new version in the containers tab. It only uses read-only Git commands in the app's folder
(`git ls-remote` and comparisons) and changes nothing there; mailcow's own `update.sh --check` is not used because it
already replaces files. Commits between two releases do not count as a new version.

**Automatically:** a [container plan](#plans-for-docker-containers) with *Also apps with an update script* runs the recipe in
its maintenance window, a reactive plan with the trigger *New app version* as soon as there is a release. Right before
running, the agent checks again and does nothing if the app is already up to date. The script backs up nothing and has no
way back: switch on *Snapshot before patching* for the group. If the script stops halfway, mailcow can stay stopped; the
job then fails and its log shows where.

**Allow it on the host** (off by default; container updates must be allowed as well, i.e. `allowAppUpdates` and
`allowPatch: All`):

```bash
sudo aiopatcher-agent policy set allowUpdateRecipes true
```

**Security:** only recipes built into the agent are run. The dashboard sends only the recipe name and a container
name; the agent detects the folder itself from the container's compose labels, checks the recipe again and refuses
scripts that group or others may write to. There is no way to enter commands in the dashboard.

### Contributing a recipe

A recipe is one JSON file in [`src/AIOPatcher.Contracts/Recipes/`](src/AIOPatcher.Contracts/Recipes/), named after
its `id`. Example ([mailcow.json](src/AIOPatcher.Contracts/Recipes/mailcow.json), shortened):

```json
{
  "id": "mailcow",
  "name": "mailcow update.sh",
  "app": "mailcow: dockerized",
  "docs": "https://docs.mailcow.email/maintenance/update/",
  "match": { "files": ["mailcow.conf", "update.sh", "generate_config.sh"], "images": ["ghcr.io/mailcow/*", "mailcow/*"] },
  "command": ["./update.sh", "--force"],
  "timeoutMinutes": 60,
  "successExitCodes": [0],
  "failurePatterns": ["Oh no, something went wrong"],
  "verify": { "projectRunning": true, "waitSeconds": 300 },
  "check": { "gitTags": "20*" },
  "notes": { "en": "Stops and restarts the whole mailcow stack …", "de": "…" }
}
```

| Field | Meaning |
|---|---|
| `id` | lowercase letters, digits and `-`; the file is `<id>.json` |
| `name`, `app` | shown in the dashboard: "Update via *name*", "*app* detected" |
| `docs` | official update guide of the app (https) |
| `match.files` | files that must all exist in the compose folder (relative paths) |
| `match.images` | at least one container of the project uses one of these images (`*` = anything) |
| `command` | the app's script, relative to the compose folder (`./…`), plus arguments. Run directly, without a shell; it must not ask questions (use the app's force/non-interactive flag) |
| `timeoutMinutes` | 1 to 180 |
| `successExitCodes` | exit codes that mean success (default `0`) |
| `failurePatterns` | output lines that mean failure even with exit code 0 |
| `verify` | `projectRunning`: containers that ran before must run again (not unhealthy); `waitSeconds`: how long to wait |
| `check` | optional, for apps installed from a Git repository: `gitTags` is the pattern of the release tags on `origin` (sorted by name, the newest must come last). Without it, the recipe can only be started by hand, not by a plan |
| `notes` | text for the confirmation dialog (`en` required, `de` welcome): what the script does, downtime, backups |

Check the app's documentation for the exact flags and what happens without a terminal (the agent closes standard
input, so a remaining prompt reads an empty answer). Run `dotnet test tests/AIOPatcher.Tests` (the test
`EveryShippedRecipe_IsValid_AndLoaded` checks every recipe file), then open a pull request with the file and a line in
the table above. Recipes reach hosts with the next agent update.

## Local policy on the host

When registering, the agent creates `policy.json` next to its certificates
(Linux: `/var/lib/aiopatcher-agent/`, Windows: `C:\ProgramData\AIOPatcher\Agent\`).
The server cannot change it; it is read again for every job. The agent reports it with the system data, so the
dashboard shows it under Host → Settings → **Local policy**. In the host list, a row of icons shows what each host
additionally allows (lit = on, dark = off); hover over an icon for the command that turns it on. Restrictions such as
*No reboot* are shown as orange badges.

```json
{
  "allowPatch": "All",
  "allowReboot": true,
  "allowSelfUpdate": true,
  "trustServerUpdates": true,
  "allowAppUpdates": true,
  "allowSystemChanges": false,
  "allowSourceFixes": true,
  "allowAutoUpdateChanges": true,
  "allowMonitoringChanges": false,
  "allowServerUpdate": false,
  "allowUpdateRecipes": false,
  "allowReleaseUpgrade": false,
  "disabledModules": []
}
```

`allowPatch`: `None`, `Security` or `All`. `allowReboot: false` prevents any reboot by AIOPatcher,
e.g. on the Proxmox host itself or the OPNsense VM. `"allowSelfUpdate": false` prevents the agent from installing
signed updates itself. `"trustServerUpdates": false` only allows updates with a release signature
(see [Agent updates](#agent-updates)). `"allowSystemChanges": true` allows changes to the firewall, SSH/RDP and
users (see [Compliance](#compliance-firewall-sshrdp-users), off by default) and removing old kernels while patching
(see [Remove old kernels](#remove-old-kernels-apt)). `"allowSourceFixes": false` prevents the agent from disabling broken package sources (see [Broken package sources](#broken-package-sources-apt)). `"allowAutoUpdateChanges": false` prevents the dashboard from turning unattended-upgrades or Windows Update off or on (see [Auto-patch](#auto-patch)). `"allowMonitoringChanges": true` allows installing, reconfiguring and uninstalling Wazuh and Checkmk clients (see [Monitoring clients](#monitoring-clients-wazuh-checkmk), off by default). `"allowAppUpdates": false` forbids program updates via winget and container updates on this host
(both also need `allowPatch: All`). `"allowUpdateRecipes": true` allows app update scripts such as mailcow's
`update.sh` (see [Container update recipes](#container-update-recipes-mailcow--co), off by default).
`"allowReleaseUpgrade": true` allows the distribution upgrade to the next release on this host (Debian: rewrite the
distribution's own sources and `full-upgrade`, Ubuntu: `do-release-upgrade`). Off by default, and of all actions this
is the one to think about twice: afterwards a host may not come back up. It also needs the *Run release upgrades*
switch in the dashboard, a snapshot that AIOPatcher takes and waits for before the job even exists, a release check
without blockers, and a confirmation per host. Right before it starts, the agent checks the host itself again and
stops at any blocker, at a changed target release, or when a package source outside Debian's own still points at the
old release. Nothing is rebooted afterwards. The policy applies in addition to the switches in the dashboard: only
what both allow is executed.

### The queue: one host after another

Hosts are not upgraded by your browser. Ticking them in the dialog puts them in a **queue** that the server works
through, and the dialog offers *right away* or *at a set time* plus a window ("new hosts are started for the next
four hours"). You can close the page, or turn your computer off; the queue is on the server, visible above the OS
inventory with what is running, what is waiting and what each host ended with.

Per host the server takes the snapshot, waits for it (up to an hour — Hetzner snapshots of big servers take their
time), creates the job, and waits for the agent's result **before the next host begins**. So there is never more
than one release upgrade in flight, and every host gets its own outcome. Before each host it checks everything
again, because hours may have passed: switch, release check without blockers, the agent, the local policy, the
snapshot path, and that the target release is still the one you confirmed — if anything changed, that host is
skipped with a reason and the queue carries on. A patch freeze holds the queue (it does not discard it), and the
emergency stop (*Automation*) stops it from beginning the next host.

If a host **fails**, the rest of its batch stays put: at the riskiest thing this tool does, somebody should look
before it goes on. You get one notification per batch, and waiting hosts can be taken out of the queue at any time;
what is already running is cancelled on the job's own page.

The **dry run** (*Inventory → OS inventory*, column *Dry run*) needs none of that: it only needs the *Upgrade
readiness* switch, because it changes nothing. On a Debian host the agent copies the package sources into
`/var/tmp/aiopatcher-release-preview`, switches the distribution's own entries to the new release there, and lets apt
read the lists and compute `full-upgrade` in that directory — with its own lists and its own cache, so no package
source, no package and no service on the host is touched, and the directory is removed afterwards. The result says
how many packages would be upgraded, added or removed, how much there is to download, what it would cost in disk
space, which packages would go, and for every source that points at the old release whether the address already
offers the new one. Ubuntu has no dry run: `do-release-upgrade` rewrites the sources itself.

### Windows: the feature update

Windows hosts are in the release check too, and the question there is a different one. The agent reads what release
is installed (product, 24H2/23H2, build) and asks Windows Update for exactly what the patch run deliberately leaves
alone: updates of the *Upgrades* category — the feature update. If one is offered, it is the next release in
*Inventory → OS inventory* and in the report, marked *Offered*.

AIOPatcher does not run it, and that is a decision, not a gap: a Windows feature update reboots the host several
times by itself, takes an hour or more, and can roll itself back — none of which fits a job that promises not to
reboot. So the button stays off with the reason "AIOPatcher does not run an upgrade for this path", and you start it
on the host (Server: from installation media, `setup.exe`; Windows Update does not offer in-place upgrades there,
which the check says as *Only from installation media*).

What it does tell you is what would stand in the way: a pending reboot (setup refuses to start at all), too little
room on the system drive (about 25 GB), and — the most common question — why nothing is offered: a policy that pins
the release (`TargetReleaseVersion`), one that forbids OS upgrades (`DisableOSUpgrade`), or a WSUS that has not
approved the feature update. Old Windows agents do not report the module, so those hosts simply stay out of the
check instead of showing empty columns.

### How long a release gets security updates

*Inventory → OS inventory* and the *Distro upgrade* report show for every Debian, Ubuntu and Windows host how long
its release still gets security updates, and the start page lists the hosts that have run out. This is the reason to
upgrade at all, so it depends on neither the *Upgrade readiness* switch nor an agent that can run the release check:
the dates come from the system the host reports anyway. Hosts without support are sorted to the top of both lists,
and the report's CSV carries the state and the date.

On Windows the **edition** decides: Enterprise and Education are serviced twelve months longer than Home and Pro, so
the same 24H2 can be out of support on one host and fine on the next — AIOPatcher reads the edition from the product
name and uses the right date. For Windows Server what counts is the end of extended support, because security
updates run until then. ESU (Extended Security Updates) is not counted: it costs, it has to be booked, and without
it the host gets nothing — which is exactly what the badge then says. LTSC and LTSB are left out on purpose: they
report the same release as ordinary Windows (LTSC 2021 reports 21H2) but run years longer, and a date that warns
years too early is worse than none.

A supported release shows its last day with security updates, and *Ends soon* appears half a year before it.
*Debian LTS* means the regular three years are over and the LTS team has taken over — the same sources keep working,
so there is nothing to do, but fewer packages and architectures are covered. *No updates* means nobody fixes holes on
this host any more; only a release upgrade brings it back into support. Ubuntu's ESM does not count as support here:
Ubuntu Pro has to be signed up for, so a host without it gets nothing after the standard five years — the hint says
so and names the date Pro would reach.

The dates are a list in the code (`DistroSupport` in `AIOPatcher.Contracts`), not a lookup on the web: the dashboard
works without internet access, and a misread third-party service would be worse than a date somebody enters by hand.
When a release appears or a distribution changes its schedule, that list is the one place to update. Proxmox VE and
Proxmox Backup Server are left out on purpose — they follow their own schedule, and the dates of the Debian base
underneath would be misleading.

### After the upgrade

AIOPatcher deliberately does not reboot after a release upgrade and removes nothing on its own. So that neither is
guesswork, the upgrade job ends with a look at what it left behind — read-only: half-configured packages
(`dpkg --audit`), services that did not survive the switch, new configuration files sitting next to yours
(`*.dpkg-dist` and friends), and the packages the old release leaves behind (`apt-get -s --purge autoremove`). The
findings are in the job's summary, so they are in the notification as well, and in full in the log.

The job page of a successful upgrade then offers the two steps themselves: **Reboot now**, and **Clean up**, which
removes the leftover packages (`apt --purge autoremove`) and the old kernels. Reboot first, then clean up —
otherwise the old kernel is still the running one and stays behind. The cleanup runs as a job of its own, needs
`allowSystemChanges` on the host, and the agent checks the simulation before it removes anything: if anything but
leftovers were affected — the running kernel, a kernel meta-package, bootloader, SSH, systemd, sudo or the agent
itself — it stops and changes nothing.

### The way back: snapshots

Every host that is mapped to Proxmox VE or Hetzner Cloud has a snapshot button in *Inventory → OS inventory* (the
arrow next to *Backup*). It lists every snapshot of that machine — the ones AIOPatcher took are marked, the ones
taken by hand are listed too, because they use the same storage — and offers two things per snapshot:

- **Delete:** the cleanup. AIOPatcher never removes a snapshot it took on its own, so after an upgrade has gone well
  and the host has rebooted, the older ones can go from here.
- **Roll back:** the way back when an upgrade or a patch run has gone wrong. The machine is reset to that snapshot
  and restarted; on Hetzner Cloud the server is rebuilt from the snapshot image. **Everything that happened since
  the snapshot is gone**, which is why it needs the *Roll back to a snapshot* switch (off by default, admins only)
  and a confirmation that names host, snapshot and date. Open jobs of that host are ended at the same time —
  otherwise the rolled-back host would pick the same job up again — and its release check is requested anew, because
  the stored one describes a state that no longer exists.

## Agent (development)

```bash
dotnet build src/AIOPatcher.Agent
```

In the dashboard under *Hosts → Add host*, generate a token, then:

```bash
src/AIOPatcher.Agent/bin/Debug/net10.0/aiopatcher-agent enroll --server https://localhost:7444 --token <token> --fingerprint <sha256> --state-dir ./agent-dev
```

```bash
src/AIOPatcher.Agent/bin/Debug/net10.0/aiopatcher-agent run --state-dir ./agent-dev
```

`aiopatcher-agent scan` shows, without a server, what the agent would report, and `aiopatcher-agent release` the
same for the release check (on Windows: which feature update Windows Update offers). Both only read. For quick tests,
start the server with `AIOPatcher__AgentCheckinIntervalSeconds=10` (default: 60).

Releases: `dotnet publish src/AIOPatcher.Agent -c Release -r linux-x64` (or `linux-arm64`, `win-x64`) produces a single
file each that needs no installed .NET runtime. Native AOT only with `-p:AgentNativeAot=true` (then only runs on the glibc of the build machine or newer).

## Development

Requirements: .NET SDK 10, Node.js 24.

```bash
dotnet tool restore
npm --prefix src/web install
```

Start the server (locally the dashboard on `https://localhost:7443`, agent API on `https://localhost:7444`;
local data goes to `src/AIOPatcher.Server/runtime-data/`):

```bash
dotnet run --project src/AIOPatcher.Server
```

The server prints the setup token for the first-time setup to the log at startup.

Frontend with hot reload (forwards `/api` to the server):

```bash
npm --prefix src/web run dev
```

Then open http://localhost:5173. `npm --prefix src/web run build` builds the frontend into `src/AIOPatcher.Server/wwwroot`.

Tests:

```bash
dotnet test AIOPatcher.slnx
```

New database migration:

```bash
dotnet ef migrations add <Name> -p src/AIOPatcher.Server -o Data/Migrations
```

> Locally 7443/7444 instead of 9443/8443, because on Windows 8443 often lies in a port range reserved by
> Hyper-V (`netsh int ipv4 show excludedportrange protocol=tcp`).

## Building the container

Builds the server, frontend and all agents (linux-x64, linux-arm64, win-x64, each as a single file without an installed .NET runtime).

```bash
docker build -t aiopatcher-server .
```

Locally without Docker: put agent builds into `src/AIOPatcher.Server/runtime-data/agents/<rid>/`, and the
development server serves them. Built on Windows (without AOT):

```bash
dotnet publish src/AIOPatcher.Agent -c Release -r linux-x64 -p:AgentNativeAot=false -o src/AIOPatcher.Server/runtime-data/agents/linux-x64
```
