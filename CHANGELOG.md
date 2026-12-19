# Changelog

All notable changes to AIOPatcher, newest first. Every version has its own section; the release workflow uses it as
the text of the GitHub release (without a section the release fails).

Section layout: **Added**, **Improved**, **Fixed**, **Upgrade notes** (only what applies).
Written for users, not as a list of commits.

## [Unreleased]

## [0.27.1] - 2026-12-19

### Improved

- **The host list shows what each host allows as icons:** every host has the same eight icons in the same order, such as system
  changes, container management or release upgrade. Lit means on, dark means off. Hover over an icon or tap it to see what it
  allows and to copy the command for turning it on. A dash means this does not exist on that host, a question mark that
  the host has not reported it. **Host → Settings → Local policy** uses the same icons.

### Fixed

- **Host list:** long notes no longer stick out past the right edge of the table.

## [0.27.0] - 2026-12-19

### Added

- **Protect from deletion:** protect a stack, a single container or a whole server that you want to keep although it rarely
  runs, such as an invoicing app you only start now and then. It is then no longer listed under **Clean up** and cannot be
  deleted from the dashboard, nor can the volumes of a protected stack. Updating, starting and stopping still work. You find
  it in the "…" menu of the stack, the container or the server; it needs admin rights.
- **Pick several stacks at once:** checkboxes in the stack list, with a bar to start, restart, stop, update, protect or delete
  everything you picked on a server. For old ones, **Select** picks what has not been used for 90 days or a year.
- **Vulnerabilities without a fix say what helps now:** the CVE page shows why there is no update (the note of the Debian or
  Ubuntu security team), what CISA and Ubuntu recommend until then, and how to limit the risk.
- **Accept until an update is available:** hides a vulnerability you cannot fix yet. As soon as there is a fix, it is back in the
  list on its own.
- **New notification "Update for a vulnerability that had no fix until now":** comes once when an update or a newer image
  appears for an actively exploited vulnerability, or for one you accepted until then. It also tells you when the fix has been out
  for two days but a host still does not offer it, usually because of a missing package source.

### Improved

- **Inventory → Stacks, rebuilt as a compact list:** tiles at the top show every server and what needs attention there, a click
  shows only that server. Below, one row per stack that expands to its containers, grouped into **Active**, **Stopped** and
  **Clean up**, with search and filters. The Containers tab of a host uses the same list.
- **Each vulnerability shows where it stands:** update available, fix published but not offered by the host yet, no fix yet, or not
  relevant according to Debian.
- **Actively exploited (KEV) is only red where there is a fix.** Overview, hosts, security page, reports, CSV and shared sites show
  the same three numbers: with a fix (red), without one yet (orange), and not relevant according to Debian (gray, does not count).
  None of them disappears: the other two are always listed next to the red number.
- **Containers tab and Inventory → Stacks use the same three levels:** a container is only red where a newer image is available.
  Accepted vulnerabilities no longer count there either; the tooltip and the list of vulnerabilities still show them.
- **New actively exploited vulnerabilities without a fix are reported once,** as a warning instead of an alarm. Before, hosts sent
  nothing at all and containers an alarm although there was nothing to install.
- **Check if fixable** sums up the result: hosts with the same package and the same answer are one entry instead of the same
  sentence for every host.

### Fixed

- **"Update failed" goes away** once the stack is up to date again, for example after you updated it by hand.
- **Accepting a vulnerability that is only in containers** now works; before, it was confirmed but nothing was saved.
- **"Unimportant" according to Debian** now only applies to packages Debian built itself. Before, the same package in an Alpine image,
  from NodeSource or on Ubuntu was hidden as well, although it can really be affected. Patch plans that start on a CVSS or EPSS
  score follow the same rule.

### Upgrade notes

- **Compliance in reports:** a host with an actively exploited vulnerability without a fix becomes compliant once you accept the
  vulnerability, best **until an update is available**. What Debian rates not relevant no longer makes a host non-compliant; the report
  still names it.
- The **KEV** column of the CSV files now only counts vulnerabilities with a fix. The other two numbers are in the new last columns
  **KEV without fix** and **KEV not relevant**.
- After the update you get one message per site listing the actively exploited vulnerabilities that have no fix yet. Some
  vulnerabilities that were hidden as "unimportant" so far can show up again.
- For the same reason, a patch plan that starts on a CVSS or EPSS score can start once after the update: on Ubuntu hosts, and
  for containers with images that are not built by Debian, such as Alpine.
- Notification channels that report actively exploited vulnerabilities also get the new event for updates that close a vulnerability
  without a fix so far. You can turn it off under **Settings → Notifications**.
- When you open a CVE, the server now also asks security-tracker.debian.org and ubuntu.com, with the CVE number only. If your
  firewall limits outgoing connections, allow both; without them only the reason is missing.
- Protected volumes are also skipped by the agent itself from this version on; until a host's agent is updated, only the
  server checks this.

## [0.26.0] - 2026-12-19

### Added

- **OPNsense updates on the overview:** a firewall with a firmware update now shows up under what needs you, with the installed
  and the new version, instead of only under **Settings → Integrations**.
- **Own notification for firewalls:** the event **Firmware updates (OPNsense)** replaces the message that used to arrive as
  "New security updates", although OPNsense does not say whether an update closes a vulnerability.

### Improved

- **One update state for every view:** overview, host list, host page, hypervisor card, reports, CSV exports and shared sites now
  read the same figures from the server. Container and program updates show up everywhere, not only on the host's tabs, and
  the figure **Pending updates** adds up system, containers and programs.
- **Actively exploited vulnerabilities (KEV)** are counted the same on the overview, in the host list, in reports and on the
  security page: including running containers and vulnerabilities without an update, without accepted ones. The host page
  now mentions them too. Accepted vulnerabilities no longer trigger a notification.
- **Agent version in the host list** now agrees with the host page: if an old agent cannot update itself (for example because
  the switch is off), the badge is gray and says why, and **Update agents** no longer counts it. A running update is shown too.
- **Held updates** no longer count as pending, because no patch job installs them. They appear next to the pending ones as
  "held", and plans no longer start a job if only held updates are left.
- **Portainer stacks count the same everywhere:** stacks that cannot be redeployed (stopped in Portainer, environment not
  reachable, integration turned off, contains AIOPatcher or Portainer itself) no longer count as updates under
  **Inventory → Stacks**, in the integration settings and in notifications, just like in the host list and in plans. The
  table still shows the new image and says why it stays.
- **Security and Containers agree:** containers of Portainer stacks now show a newer image on the security page and in the
  CVE search too, with the same reason if it cannot be installed. **Update containers** there also redeploys the affected
  Portainer stacks.
- **Security page:** the figure **Without update** and the filter **No update** no longer include vulnerabilities for which a newer
  container image is available.

### Fixed

- With **Container checks** turned off, old results kept counting as updates. They are now dropped, and the Containers tab says
  that the checks are off. After turning them on again, all images are checked anew.
- The figure **Update failed** under **Inventory → Stacks** only knew Portainer stacks. It now includes stacks the agent updates,
  and the stack itself shows a badge with a link to the failed job until the next update works or you mark the job as seen.
- Apps with their own update script (e.g. mailcow): if checking for a new version failed, the known new version still counted as
  an update but was no longer shown. Both are visible now.
- **Inventory → Programs** no longer includes revoked hosts.
- **Hosts:** on narrower screens the badges in the list were cut off ("K…" instead of "KEV"). They now move to a second line.
- **Inventory → Stacks** offered **Update stack** for the stack AIOPatcher or Portainer itself runs in. That update would have
  switched itself off halfway; it is now blocked, please update such a stack by hand.

### Upgrade notes

- Figures can change after the update without anything having happened on your hosts: held updates drop out of **Pending
  updates**, containers and programs come in, and KEV counts vulnerabilities instead of updates.
- **Reports:** a host with an actively exploited vulnerability in a running container, or with one that has no update yet, is no
  longer compliant. Accept the vulnerability on the security page if you can live with the risk. Held security updates keep
  aging as before.
- **Notifications:** channels that had "New security updates" selected also get **Firmware updates (OPNsense)** automatically. Turn
  it off in the channel if you do not want it.
- CSV exports have new columns at the end (container updates, program updates, held). The existing columns stay where they were.
- Shared sites also send the number of container, program and held updates per host to the other instance.

## [0.25.0] - 2026-12-19

Container plans now also update Portainer stacks, instead of skipping them although new images were shown.

### Added

- **Portainer stacks in container plans:** with the new switch **Also Portainer stacks** in a group, the plan has Portainer
  redeploy stacks with new images, through the Portainer you connected under **Settings → Integrations**. Schedule, approval,
  snapshot, backup check, maintenance window and the waiting time of reactive plans apply as usual; the run page shows the
  log of every stack under **Stack log**.
- **Excluded containers are protected:** Portainer can only redeploy a whole stack. If a container you excluded (e.g.
  `*mariadb*`) has a new image too, or that cannot be checked, the stack stays as it is and the run names the container.
- **Update stack in the Containers tab:** stacks from a connected Portainer get the button right on the host, no longer only
  under **Inventory → Stacks**.

### Improved

- **The same number everywhere:** updates that go through Portainer now count in the host list and the overview as well.
  Where an update is not possible, the reason is next to the container, e.g. that the stack is stopped in Portainer or
  contains AIOPatcher itself.
- **"Nothing to do" instead of "Succeeded":** a run that did not update anything now says so, and it lists what it left out
  and why.
- **Before redeploying a stack**, AIOPatcher names the stopped containers that will start again in the process.
- The update history of the stacks says which plan or person started an update, in plain words.

### Fixed

- The figures at the top of **Inventory → Stacks** no longer count a stack twice if both Portainer and the agent report it.
- On phones the name of a stack is no longer cut off by the update button.

### Upgrade notes

- **Existing container plans stay as they are:** switch on **Also Portainer stacks** in their groups if you want it. In new
  plans it is already on. The plan editor tells you if a plan leaves out stacks with new images.
- A redeploy also starts stopped containers of the stack, and stacks from Git get the latest state of the repository. If you
  do not want that for a stack, exclude it by name under **Never these**.
- For images already known as new, the waiting time of reactive plans starts with their last registry check, so they may
  wait once more after the upgrade.
- Only the server changes; agents need nothing new. The database is adjusted on the first start.

## [0.24.0] - 2026-12-19

Every host now has a job queue. Start what you need, one thing after the other, without waiting for the previous job to
finish: the next one runs as soon as the host is free.

### Added

- **Job queue per host:** if a job is already running on a host, the next one now waits for its turn instead of being
  refused with "A job is already queued or running". Jobs run one after the other in the order you started them, and the
  rest continues if one fails. This applies to everything you start yourself: patches, scans, reboots, program and container
  updates, container management and system changes.
- **See and cancel what is waiting:** the host page lists the running job and everything after it, each waiting job with
  its own **Cancel**. The job lists and the job page show how many jobs come first and which ones.

### Improved

- **No duplicates:** if exactly the same job is already waiting or running on the host, it is not added again, so a double
  click does not reboot a host twice. Containers that are already part of a waiting update are not updated a second time.
- **Release upgrades stay on their own:** they only start on a host with nothing else running or waiting, and nothing can
  be queued on that host until the upgrade is done. Patch plans also still wait until the host is free.
- **Deadline for queued jobs:** the time under **Cancel queued jobs** no longer runs while a job only waits for another one
  on the same host. If the host does not check in, its waiting jobs are cancelled as before.
- **Reclaim space** and editing a compose file say so when they have to wait for another job on the host, and opening the
  dialog again picks up the request that is already waiting.

### Upgrade notes

- **What used to be refused now runs later.** A reboot or an update that you start while a host is busy is carried out as
  soon as its turn comes. If you change your mind, cancel it on the host page.
- Only the server changes; agents need nothing new for the queue. The database is adjusted on the first start.

## [0.23.0] - 2026-12-14

Managing containers gets complete in this release: containers started with `docker run` can be updated like those from
Compose, mailcow can update itself through a plan, and what is left over from old stacks has its own place to clean up.
The number of container updates is now the same on every page, and vulnerabilities in stopped containers no longer
count as findings.

### Added

- **Single containers can be updated:** containers started with `docker run` now have the same **Update** button as Compose
  containers and are part of **Update all** and container plans. The agent recreates them with the same settings on the new
  image and keeps the old container until the new one runs; if it does not come up, the old one is put back. Where that
  would not be safe (for example started with `--rm`, or other containers use its network), the tab says why.
- **Clean up:** containers left over from old stacks, because the compose file is gone or the service is no longer in it, now
  have their own section at the end of the **Containers** tab. Stopped ones can be deleted in one go if container management
  is allowed on the host; otherwise the section shows how to allow it. Volumes are only deleted if you tick the box.
- **mailcow updates itself:** container plans can now run the update script of apps that bring their own, such as mailcow's
  `update.sh`. Switch on **Also apps with an update script** in a group of the plan. The script only runs if there is a new
  release, in the plan's maintenance window and with its approval and snapshot settings. It is off by default because the
  whole app restarts; with mailcow, mail is unavailable for a few minutes.
- **New mailcow versions are detected:** the **Containers** tab shows the installed and the new version next to **Update via
  mailcow update.sh**, or that everything is up to date. A new version is reported through the existing container updates
  notification, once per version.
- **New trigger "New app version"** for reactive plans: the plan starts as soon as there is a new release of such an app.
  The other container triggers, for example "Actively exploited", also cover these apps if the group may run their scripts
  and there is a new version.

### Improved

- **The Containers tab at a glance:** the top now says how many updates there are, what runs, what is stopped, what has a
  problem and what can be cleaned up. A container that stopped with an error more than a week ago is no longer shown in red.
- **Vulnerabilities in stopped containers are no longer findings:** they cannot be attacked right now, so they do not count
  under **Security** and send no notification. A switch shows them, and the page of a CVE lists them separately under "Not
  running". A leftover that is still running does count, because it can be attacked.
- **Container updates on the overview:** the tile of each host and the figure for pending updates now show them.

### Fixed

- **The same number of container updates everywhere:** the overview and the hosts list also counted leftovers, Portainer
  containers and others that cannot be updated here, so they showed more than the Containers tab. Now only real updates
  count: complete Compose stacks and single containers, running or stopped. Apps such as mailcow count once, when there is a
  new version.
- New images are no longer reported for leftovers of old stacks and for containers that cannot be updated here.
- After an update via mailcow update.sh, the container list is refreshed right away instead of only with the next regular
  report.

### Upgrade notes

- **Existing container plans now also update single containers** (`docker run`) that match. Files changed inside such a
  container outside of volumes are lost when it is recreated. To leave one out, add it to **Never these** in the plan.
- Updating single containers needs the agent of this version; until it has updated itself, they show "agent too old".
- **The number of container updates can drop** after the update: leftovers and containers that cannot be updated here are no
  longer part of it.
- Deleting leftovers needs **Settings → Features & security → Manage containers (mini Docker manager)** and, on the host,
  `sudo aiopatcher-agent policy set allowContainerManagement true`. Both are off by default.
- For mailcow in a plan you need: the **Program and container updates** switch, the agent of this version on the host, and
  `sudo aiopatcher-agent policy set allowUpdateRecipes true` there. Until the script is allowed on the host, the agent does
  not check for new versions either.
- The update script backs up nothing itself. Switch on **Snapshot before patching** for the group: if the script stops
  halfway, mailcow can stay stopped.

## [0.22.0] - 2026-12-14

Patch plans learn two things in this release: they can update Docker containers, and they can start by themselves the
moment something happens, for example when a hole on one of your hosts is being exploited. Containers whose service is
no longer in the compose file are now recognized and no longer hold up the rest of their stack.

### Added

- **Patch plans for Docker containers:** a plan can now update containers instead of the operating system. Choose
  **What to update → Docker containers** in the plan editor, or start from the "Containers weekly" template. The plan
  installs the new image of every matching Compose container, with the same groups, approval, snapshot and backup check
  as other plans. "Only these" and "Never these" pick containers by name, image or stack (`*postgres*`); the editor shows
  how many match and how many have a new image. A host can be in a container plan in addition to its patch plan.
- **Reactive patch plans:** plans that start by themselves as soon as something happens, and only for the affected hosts.
  Choose **When to start → On events**. Triggers for the operating system: actively exploited hole (CISA KEV), known
  ransomware campaign, CVSS from a value (e.g. 9), EPSS from a percentage, any new security update, specific packages
  or KB numbers, many open security updates, updates open for too long, reboot pending, maintenance window missed. For
  containers: new image, container unhealthy or restarting, exploited hole, ransomware, CVSS, EPSS and missed window.
- **You decide how eager they are:** at any time or only in a time window, after a waiting time, with a minimum interval
  per host, and with or without respect for patch freezes. Every event triggers once per host. Before saving, the editor
  shows which hosts already match; these only start if you ask for it.
- **Eight new templates**, among them "Emergency: actively exploited", "Critical holes overnight", "Catch up" for hosts
  that are not always on, and "New images after 24 hours".
- **New notification "Patch plan was triggered (event)"** with the reason. It also appears on the page of the run. New
  channels have it selected; for existing ones, switch it on under **Settings → Notifications**.
- **Leftover containers are marked:** the agent now looks into the compose file of every stack and checks whether the
  service of each container is still in it. If it was removed or renamed, the container carries the badge **leftover**
  in the **Containers** tab, with the service and the file in the tooltip. Such a container cannot be updated through
  Compose, so the update button is gone and "Update all" lists it under "Skipped" beforehand instead of failing on it.
  If the whole compose file or its folder is gone, **file missing** now shows at the name as well, not only once there
  is a new image.

### Improved

- **When a stopped container last ran:** the **Containers** tab now says "last ran 812 days ago" (exact time in the
  tooltip), and so do the dialogs before an update. This also survives the update: a stopped container is recreated
  without being started, and Docker then no longer knows that it ever ran. AIOPatcher keeps the last known time.
- **The host page lists all plans of a host:** container plans and reactive plans appear below the patch plan.
- **No more gap in the plan overview:** the last card fills up its row.

### Fixed

- **CVSS values no longer disappear after a scan:** every update scan cleared the CVSS value of the pending updates until
  the next CVE lookup filled it in again.
- **Leftover containers no longer block the rest of their stack:** if a container's service had since been removed
  from or renamed in the compose file, `docker compose` answered "no such service" and the agent reported every
  selected container of that stack as failed, including those it could have updated. Such a container is now skipped
  with the reason and the file it is missing from, and the other services of the stack are updated. The leftover
  itself is not touched; remove it if you no longer need it.
- **Containers from the days of Compose v1:** Compose v2 recreates `stack_web_1` as `stack-web-1`. The agent kept
  looking for the old name and would report a successful update as "missing after the update". It now follows the
  container to its new name and mentions it in the log.

- **Security fix in a .NET package:** the server now ships the fixed version of `Microsoft.Bcl.Cryptography`
  (CVE-2026-128145, denial of service through crafted input, CVSS 7.5).

### Upgrade notes

- **Container plans need a switch:** turn on **Settings → Features & security → Program and container updates** (off
  by default). The host's own `policy.json` still has the last word.
- **A reactive plan installs everything its groups cover** on the affected host, not only the update that triggered it.
  Limit the scope in the group (e.g. security updates only) if you want less.
- **For container images, AIOPatcher only knows holes that are exploited or have an EPSS of 5 % or more.** The CVSS and
  EPSS triggers of container plans can only react to those.
- **Existing plans stay as they are.** "All other hosts" and "one plan per host" now count separately for patch plans and
  container plans; reactive plans are independent of both.
- **Leftovers and both container fixes come with the agent:** they take effect on a host once its agent has updated
  itself. Checking for leftovers needs Compose v2 (`docker compose`); with the old `docker-compose` they only show up
  during an update.
- For stopped containers that were updated before this version, the time of their last run is already lost; they show
  "created" without a time.

## [0.21.1] - 2026-12-08

A fix for patch jobs with reboot on LXC containers, plus small corrections to tables and the OS inventory.

### Improved

- **Tables line up with their card title:** in every card with a table, the first column started 6 px further left
  than the heading above it and the last column ended 6 px further right. Both edges now keep the same margin as the
  title, while the columns in between stay as compact as before.
- **The switch that is missing is named:** with "Run release upgrades" turned off, the upgrade button was simply
  gone while the row still read "Ready", and nothing said why. **Inventory → OS inventory** now names the switch and
  links to **Settings → Features & security** — but only while a host is actually waiting for it.

### Fixed

- **Reboots of LXC containers (e.g. on Proxmox) are recognized:** the agent read the uptime of the Proxmox node
  instead of the container's own. After a patch job with reboot it therefore missed that the container had come back,
  forced two more reboots three minutes apart and finally reported "Reboot was triggered but did not happen" — while
  the job sat waiting for 15 minutes. The agent now counts from the container's own start, so the job finishes right
  after the first reboot. The uptime shown for containers is now theirs as well, not the node's.
- **Empty strip under short tables:** every table inside a card kept 12 px free for a scrollbar that is rarely there,
  so a card with one or two rows looked lopsided — the row sat at the top, the space below it did not. Cards are now
  as tall as their content, and the scrollbar appears over the last row while you scroll sideways.
- **"Dry run" on Ubuntu, Proxmox and Windows hosts:** the greyed-out button read as if AIOPatcher could not upgrade
  those hosts at all. It can — Ubuntu goes through `do-release-upgrade` as before. Only the dry run is missing,
  because that path computes nothing up front. Those hosts now show a dash in **Inventory → OS inventory**, and the
  tooltip names the reason for that host instead of listing every case.

### Upgrade notes

- **The container fix comes with the agent:** a container recognizes its reboot only once its agent has updated
  itself to 0.21.1. Until then a patch job with reboot behaves as before. If a job from before the update stands at
  "Reboot was triggered but did not happen", the updates were installed and the container did restart; the message
  is wrong.

## [0.21.0] - 2026-12-05

Everything around the distribution release this time: why you would upgrade at all (support dates, now for Windows
too), what the upgrade would do before you start it, who runs it (the server, host after host), what is left
afterwards, and the way back.

### Added

- **How long a release still gets security updates:** AIOPatcher told you which release came next, but never the
  reason to go there — whether the current one is still supported. **Inventory → OS inventory** and the **Distro
  upgrade** report now show that per host, and the start page lists the hosts that have run out, so a host on a dead
  release stops being something you have to remember. A supported release shows its last day with security updates;
  **Ends soon** appears half a year before that; **Debian LTS** means the regular three years are over and the LTS
  team has taken over, which needs no action from you (the same sources keep working, with fewer packages and
  architectures covered); **No updates** means nobody fixes holes on this host any more, and only a release upgrade
  brings it back. Hosts without support are sorted to the top of both lists and the report's CSV has two new columns.
  Ubuntu's ESM is not counted as support: Ubuntu Pro has to be signed up for, so a host without it gets nothing after
  the standard five years — the hint says so and names the date Pro would reach. The dates are a list inside
  AIOPatcher, not a lookup on the web, so this works without internet access; Proxmox VE and Proxmox Backup Server
  are left out on purpose, because they follow their own schedule and the dates of the Debian base underneath would
  be misleading. None of this needs the *Upgrade readiness* switch or a release check: the dates come from the system
  the host reports anyway.
- **Windows is in the release check: the feature update, and the support dates:** until now **Inventory → OS
  inventory** had nothing to say about a Windows host — no next release, no date, empty columns. Now the agent reads
  which release is installed (product, 24H2/23H2, build) and asks Windows Update for exactly what the patch run
  deliberately leaves alone: the feature update. If one is offered, it shows up as the next release, marked
  *Offered*. AIOPatcher does not run it, and that stays deliberate: a feature update reboots the host several times
  by itself and can roll itself back, which does not fit a job that promises not to reboot — so the button stays off
  with that as its reason, and you start it on the host. What the check does tell you is what would stand in the way:
  a pending reboot, too little room on the system drive, and the most common question of all — why nothing is offered
  (a policy pinning the release, one forbidding OS upgrades, or a WSUS that has not approved it). Windows Server says
  *Only from installation media*, because Windows Update does not offer in-place upgrades there. For the support
  dates the **edition** decides: Enterprise and Education are serviced twelve months longer than Home and Pro, so the
  same 24H2 can be out of support on one host and fine on the next. For Windows Server the end of extended support
  counts, because security updates run until then. ESU is not counted (it costs and has to be booked), and LTSC/LTSB
  get no date at all rather than a wrong one — they report the same release as ordinary Windows but run years longer.
- **Dry run before a release upgrade (Debian):** until now the only way to find out what the upgrade would do to a
  host was to run it. **Inventory → OS inventory** has a new **Dry run** column: it asks the host to compute the
  upgrade with the package sources of the new release and tells you how many packages would be upgraded, added or
  removed, which ones would go, how much there is to download and what it costs in disk space — plus, for every
  source that still points at the old release, whether the address already offers the new one ("already offers
  trixie — switching it over is enough" or "does not have trixie — disable it first"). That last part is the answer
  to the most common blocker. Nothing on the host is touched: the agent copies the sources into a directory under
  `/var/tmp`, lets apt read its lists and compute there, and removes the directory afterwards. The dry run needs
  neither the "Run release upgrades" switch nor a snapshot nor a release on the host itself — only "Upgrade
  readiness", so you can look before you decide anything. It is also in the upgrade dialog, right next to the
  checkbox. Ubuntu has no dry run, because `do-release-upgrade` rewrites the package sources itself.
- **After a release upgrade: the job says what is left, and offers to do it:** AIOPatcher deliberately does not
  reboot after an upgrade and removes nothing by itself — but it also said nothing about what the upgrade had left
  on the host. A finished upgrade now ends with a look around (read-only) and names it in its summary, so it is in
  the notification too: packages left half-configured, services that did not survive the switch, new configuration
  files sitting next to yours (`*.dpkg-dist` and friends) and the packages the old release leaves behind, with the
  space they take. The job page of a successful upgrade has the two steps as buttons: **Reboot now** and **Clean
  up** — in that order, because the old kernel is still the running one until you reboot. Cleaning up removes the
  leftover packages (`apt --purge autoremove`) and the old kernels; it runs as a job with a log, needs
  `allowSystemChanges` on the host, and the agent reads the simulation first: if anything but leftovers would go —
  the running kernel, a kernel meta-package, bootloader, SSH, systemd, sudo or the agent itself — it stops and
  changes nothing.
- **The way back: snapshots from the dashboard, with roll back and cleanup:** AIOPatcher took a snapshot before
  every release upgrade and then left you alone with it — rolling back meant opening Proxmox or the Hetzner console,
  and no snapshot was ever cleaned up again. **Inventory → OS inventory** now has a snapshot button per host (the
  arrow next to *Backup*) that lists every snapshot of that machine, with the ones AIOPatcher took marked as such,
  and offers two things: **Delete**, so the snapshots of upgrades that went well do not pile up (nothing is deleted
  automatically — the older ones go once the host has rebooted and is fine), and **Roll back**, the way back when an
  upgrade or a patch run has gone wrong. Rolling back resets the machine to that snapshot and restarts it; on
  Hetzner Cloud the server is rebuilt from the snapshot image. Everything that happened since the snapshot is gone,
  so it needs its own switch — **Roll back to a snapshot** under *Settings → Features & security*, off by default,
  rated high risk, admins only — and a confirmation that names host, snapshot and date. AIOPatcher also ends the
  open jobs of that host (otherwise the rolled-back host would pick the same job up again, possibly the upgrade that
  just failed) and asks it for a fresh release check. Deleting and taking snapshots needs no new switch.

### Improved

- **Release upgrades now run from a queue on the server, at a time of your choosing:** picking several hosts used to
  mean the browser worked through them — it took a snapshot of each one while you waited (the request could sit
  there for minutes), created every job right away so all hosts upgraded *at the same time*, and if you closed the
  tab the rest of the list never happened. Now ticking the hosts puts them in a **queue**: the server takes each
  snapshot, waits for it, runs the upgrade and waits for the result **before the next host begins**, so there is
  never more than one release upgrade in flight. The dialog asks when the queue should start — right away or at a
  set time — and for how long new hosts may be started ("within the next 4 hours"), which is the point: you can
  queue the upgrades at your desk and let them run at night. Close the page or shut your computer down, it keeps
  going. **Inventory → OS inventory** shows the queue above the list with what is running, what is waiting and what
  each host ended with, and waiting hosts can be taken out again. If a host fails, the rest of its batch stays put
  so you can look first, and you get one notification per batch instead of one per host. Before each host the server
  checks everything again — switch, blockers, agent, local policy, snapshot path and the target release you
  confirmed — and skips that one with a reason if something changed in the meantime. A patch freeze holds the queue
  instead of discarding it, and the snapshot may now take up to an hour (it used to be five minutes, because an
  HTTP request cannot wait longer than that).

### Fixed

- **A host with third-party package sources no longer looks ready for a release upgrade when it is not:** on Debian,
  AIOPatcher switches only the distribution's own package sources, and the upgrade stops before it changes anything
  while another source still points at the old release. The release check listed those sources as a note, though —
  so the host showed up as **Ready**, the button was live, a snapshot was taken, and only then did the host reject
  the job. A third-party source that points at the running release (`bookworm`, `bookworm-updates`) is now a
  blocker, and it names the sources that are in the way: the button stays greyed out until they point at the new
  release or are disabled. On Ubuntu it stays a note — `do-release-upgrade` turns those sources off by itself.
- **Sizes in the agent's texts are no longer written in the host's language:** a host with a German locale wrote
  "1,8 GB" into otherwise English job summaries ("Removed 12 old kernel(s), 1,8 GB freed", the release check's disk
  findings). Sizes now always use a dot, whatever language the host runs in.

### Upgrade notes

- **Agents update themselves**, and they need to: the dry run, the cleanup and the Windows release check all run on
  the host. Until a host has updated, the dry run button stays greyed out with "cannot do the dry run yet", cleaning
  up is refused, and Windows hosts stay out of the release check (no empty columns, they simply do not appear yet).
- **Cleaning up needs a release on the host**, the same one as removing old kernels while patching:
  `sudo aiopatcher-agent policy set allowSystemChanges true`. Without it the host rejects the job.
- **Rolling back stays off until you turn it on:** the new **Roll back to a snapshot** switch under *Settings →
  Features & security* is off, rated high risk and for admins only. On Proxmox VE the integration's user needs two
  more privileges for it — `VM.Snapshot.Rollback` to roll back and `VM.PowerMgmt` so the machine starts again
  afterwards. Add them only if you want that way back:
  `pveum role modify AIOPatcher -privs "VM.Audit VM.Snapshot VM.Snapshot.Rollback VM.PowerMgmt Datastore.Audit Sys.Audit"`.
  Hetzner Cloud needs nothing extra. Listing, taking and deleting snapshots works as before.
- **Release upgrades you start now go into the queue** instead of being set up while the dialog waits. Nothing to do
  for it, but it looks different: the dialog closes right away, and the queue above the OS inventory shows where the
  server is. Upgrades begin within about 15 seconds, or at the time you picked.

## [0.20.0] - 2026-12-04

Distribution upgrades are the theme of this release. Until now AIOPatcher told you which Linux hosts were ready for
the next release and left the rest to you; it can now run that upgrade too — behind a switch that is off, after a
snapshot it takes and waits for, and with every host confirmed by hand. The new **OS inventory** tab puts the whole
picture on one page: which system, which kernel, which release each host is on, and what is in the way.

### Added
- **Run the release upgrade from the dashboard (Debian/Ubuntu), with a snapshot first:** the distro upgrade was
  read-only until now - AIOPatcher told you a host was ready and left the upgrade to you. The new **Run release
  upgrades** switch (Settings → Features & security, off by default, rated high risk) turns it into a button in the
  OS inventory. It is deliberately hard to fire by accident: AIOPatcher takes a snapshot of the host's VM and waits
  for it, and only then does the job exist - if the snapshot fails, nothing happens. Every host has to be ready with
  no blockers, has to allow it in its own `policy.json`
  (`sudo aiopatcher-agent policy set allowReleaseUpgrade true`), and is ticked off separately in the dialog, even
  when you upgrade several at once. Right before it starts, the agent checks the host again and stops at any blocker,
  at a changed target release, or when a package source outside Debian's own still points at the old release; on
  Debian it rewrites only the distribution's own sources, with a backup of every file. Nothing is rebooted
  afterwards - that stays your call, and the host shows "Reboot required" until you do. Only admins see the button.
- **New "OS inventory" tab under Inventory:** which operating system, which version and which kernel each host runs
  was only visible host by host. The new tab lists every host of the selected site with its operating system,
  release codename, running kernel, the result of the last release check (Ready, blockers, never checked), the next
  release and when it was last checked. "Check all now" asks every Linux host again, exactly like the Distro upgrade
  report; the check itself only reads. Each row also has two quick buttons for the moment before an upgrade:
  **Snapshot** takes a snapshot of the host's VM on Proxmox VE (or Hetzner Cloud) and keeps it, and **Backup** says
  how old the latest backup of that VM is — it reads the backup, it does not start one. Both are greyed out with a
  tooltip when the host is not mapped to a connection, when the connection cannot do it, or when the "Test
  snapshots" switch is off. Windows hosts are listed with their system and kernel, without a release check.

### Improved
- **"Update containers" straight from the Security page:** a vulnerability that sits only in container images was
  listed as "No update", even when a newer image was already waiting in the registry — the hover card said so, but
  there was nothing to press. The status column now shows **Update containers** for those, and the button queues one
  job per affected host that updates exactly the containers carrying the vulnerability. Containers that cannot be
  updated from here (no compose file, Portainer, an update recipe of their own) are left out and named, and a host
  that already has a job running is skipped instead of failing.
- **Approving a run takes one click:** a run waiting for approval could only be released on the run page, and the
  start page offered the button only when exactly one run was waiting. "Needs attention" now always has **Approve**
  next to "Show run", and a plan whose run is waiting shows the same button on its card under Patch plans.
- **Failed jobs can be ticked off:** "Needs attention" counted every failed job of the last 7 days, so a handful of
  jobs that you had already looked at kept the start page red for a week. Next to "Show jobs" there is now "Mark as
  seen", and a failed job itself has the same button; the job list shows a small "seen" badge and the job page can
  reopen it again. Nothing is deleted - status, result and log stay exactly as they were, only the reminder stops.

### Upgrade notes

- **Nothing upgrades itself after this update:** running release upgrades needs two switches that are both off until
  you turn them on — "Run release upgrades" under **Settings → Features & security** (rated high risk, admins only),
  and a per-host release on the host itself, once:
  `sudo aiopatcher-agent policy set allowReleaseUpgrade true`. On top of that the host has to pass its release check
  without blockers and be mapped to a Proxmox VE or Hetzner Cloud connection, because without a snapshot there is no
  upgrade.
- **Agents update themselves**, and they need to: the release upgrade runs in the agent. Until a host has updated,
  the button stays greyed out with "The agent on this host cannot do this yet".
- **A release upgrade does not reboot the host.** When it is through, the host asks for a reboot like after any
  kernel update — you decide when.

## [0.19.0] - 2026-12-04

Windows updates that refuse to install are the theme of this release: the dashboard now says why one failed, and it
can do the two things that used to mean a remote session — install the missing package from the Microsoft Update
Catalog and repair Windows servicing. A single broken update no longer brings a patch plan to a halt, and the
vulnerability lists finally separate what matters from what never will.

### Added

- **A Windows update that fails now says why:** a patch job only reported "3 of 4 update(s) installed, 1 failed" —
  which update failed, and why, was buried in the log. The job page now lists every update the host could not
  install with its KB number, the error code and what that code means, plus the next steps: search it in the
  Microsoft Update Catalog, open the KB article, or hold it (with a reason and a deadline) so it is no longer
  retried. A short guide next to it walks through the usual way out: repair the component store, patch again, and
  if that does not help, install the full package from the catalog. Explained codes include 0x800F0991, 0x800F0984,
  0x800F0831, 0x800F0922, 0x800F081F, 0x80073701, 0x80070643 and 0x80248007, plus the common download, service and
  disk-space errors. The job's result line — and with it the notification — now names the KB numbers and codes as
  well.
- **Install a single update package from the dashboard (Windows):** when Windows keeps refusing an update because a
  prerequisite is missing — the classic 0x800F0991 — the way out was to download the package from the Microsoft
  Update Catalog, copy it to the host and run DISM there by hand. A Windows host's **Updates** tab now has **Install
  package**: you look the package up in the catalog (the button takes you there, prefilled with the KB number of the
  failed update), then either upload the `.msu`/`.cab` file or paste its download link. The server keeps the file,
  the agent fetches it over its own connection, compares the SHA-256 and installs it with DISM — as a job with a
  live log. Only admins; the server only downloads from Microsoft's own download addresses, and it never searches
  the catalog itself.
- **Repair Windows servicing:** the same tab now has **Repair Windows servicing**, which runs
  `DISM /Online /Cleanup-Image /RestoreHealth` and then `sfc /scannow` as a job with a live log — the step that
  fixes most failing updates, without a remote session. It installs no updates and never reboots.

### Improved

- **One broken update no longer stops the patch plan:** a single update that failed made the whole job "failed", and
  with the usual failure policy the plan paused at the end of the group — every month, as long as the update stayed
  broken. A job that installed part of its updates and failed on the rest now ends as **"Done with errors"**
  (orange): the plan carries on, the host's line in the run says that not everything went through, and the
  notification goes out as a warning instead of an alarm. The job page still names every failed update with its
  reason. A job where nothing was installed stays a failure, and the "Errors" filter in the job list shows both.
- **Failed jobs are on the start page:** a job that failed only showed up in a notification and in the job list —
  if you missed the message, nothing on the dashboard mentioned it again. "Needs attention" now counts the jobs that
  failed in the last 7 days and takes you straight to the one job, or to the job list filtered to errors. Jobs that
  ended as "Done with errors" are deliberately left out: they are not holding anything up.
- **An update that keeps failing says so:** the update list of a host now carries "failed 3 times" on an update that
  the last patch jobs could not install, with the code of the last attempt and when it was. An update that has been
  pending for more than 30 days shows its age in orange. Both make the one update that always stays behind easy to
  spot in a long list.
- **"Run again" on a job:** after a job that failed you had to go back to the host and start the same thing by hand.
  A finished scan, patch or reboot job now has a button that queues it again with the same settings — the old job
  stays in the history.
- **A failed Linux patch job names the reason:** the result was always "apt-get exited with code 100. See the log for
  details." — so every failure meant opening the log. The decisive lines of apt and dpkg (the broken package, the
  unreachable source, no space left) are now part of the result, and therefore of the notification as well.
- **The update list of a Windows host reads properly:** it used the columns of a Linux host, so every update said
  "Installed: new" and carried its KB number under "Available". A Windows host now gets the columns it deserves:
  Update, KB, vulnerabilities, classification and since when it has been pending.
- **Vulnerable containers are no longer invisible:** the CVE page looked at host packages only, so a KEV
  vulnerability sitting in the image of a running container reported "None of your hosts is affected" — and on the
  security page that CVE did not appear at all. Both now count containers as well: the CVE page lists every
  container whose image carries the vulnerability, with its host and whether a newer image is already waiting in the
  registry, and the security page has an "Affected" column covering hosts and containers. The search there matches
  container names too.
- **What Debian calls unimportant is out of the way:** the vulnerability lists were dominated by entries from 2004
  to 2011 that nobody will ever fix — OSV only says whether a vulnerability is open for your version, not whether
  the distribution considers it a problem at all. AIOPatcher now reads the Debian security tracker once a week and
  keeps the pairs of source package and CVE that Debian rates "unimportant" in every release. Those rows are folded
  away behind a switch that says how many there are, and they are left out of the figures on the Security page.
  **Anything in the CISA KEV catalog always stays visible** and only gets a "Debian: unimportant" badge next to it,
  so you see both verdicts and can judge for yourself. Applies to Debian packages; Ubuntu is unchanged.
- **Container vulnerabilities: fewer false alarms, clearer names:** a Debian-based image listed hundreds of kernel
  CVEs, some of them from 2004. They came from `linux-libc-dev` — header files; a container never runs its own
  kernel, it uses the host's. Kernel source packages are now left out when an image is matched, and the list names
  the package that is really installed instead of the source package it is built from ("apache2-utils", with
  "source package apache2" underneath), so a web proxy no longer looks as if it were running Apache. Host scans are
  unchanged: there the kernel really does run.
- **The search finds pending updates:** Ctrl+K knew pages, hosts and CVE numbers — so "which hosts need KB5050009?"
  meant opening host after host. Typing a KB number or part of a package name now lists the hosts that have that
  update pending, with site and how long it has been waiting, and takes you to the host's update tab.
- **Host list and pending updates as CSV:** the patch report and the upgrade report could already be downloaded,
  the lists could not. Hosts now has a "CSV" button (the hosts of the selected site with their updates, status,
  plan and tags), and a host's update tab has one for the updates it has open — security only, if that is the
  filter. Both open in Excel with the right separator and umlauts.
- **Filters stay where you put them:** the filters on Jobs, Security, Stacks, Backups and Utilization lived only in
  the page and were gone after every reload. They are now part of the address, so reloading keeps them and a link
  like `/jobs?filter=failed` or `/security?kev=1` opens the same view for a colleague. The browser's back button
  still leaves the page instead of undoing filters one by one.
- **The job list no longer ends silently:** it showed the last 200 jobs and gave no sign that there were more.
  "Load 200 more" now walks back through the history, up to 2000 jobs.
- **"Add host" waits with you:** after copying the install command you had to close the window and look at the host
  list to see whether anything happened. The window now says "Waiting for the host to report in …" and turns into
  "web01 has reported in." with a button straight to the host, as soon as the agent registers. If the token expires
  unused, it says so.

### Fixed

- **An update Windows cannot download no longer passes as a success:** if Windows Update failed to download one of
  the updates, the agent skipped it with one line in the log and the job could still end as "succeeded". Such an
  update now counts as failed, with its error code, like any other failure.

### Upgrade notes

- **Agents update themselves**, and they need to: the reasons for failed Windows updates, "Done with errors" and the
  two new Windows actions all come from the agent. Until a host has updated, its jobs behave as before.
- **Installing packages by hand is off:** the new switch under **Settings → Features & security** — "Update packages
  by hand (Windows)" — is off and marked high risk. Every host also has to allow it locally, once:
  `aiopatcher-agent policy set allowUpdateFixes true`. Without both, the buttons stay greyed out.
- **One new outbound connection:** the server fetches `security-tracker.debian.org` once a week (16 MB) for Debian's
  ratings. If it cannot reach it, nothing breaks — the vulnerability lists simply stay as verbose as before.

## [0.18.5] - 2026-12-03

### Added
- **Queued jobs can expire:** while a host was switched off, a job for it stayed queued until the host came back, so
  jobs piled up for hosts that only run now and then. Settings → General → "Jobs without a maintenance window" sets
  a deadline, after which the job is cancelled with the reason noted on it. The default is 24 hours, from 6 hours up
  to 7 days can be picked, and "Never (jobs stay queued)" keeps the old behaviour. If the agent fetches the job at
  the last moment, it still runs to the end. Jobs from patch plans are not affected: those expire at the end of
  their maintenance window as before.

### Improved
- **More pages keep themselves up to date:** Security, Software, Patch rules, Sites, Users, Checks, IP addresses and
  the patch report only loaded once, when you opened them — anything that happened afterwards showed up only after
  you reloaded the page. They now refresh every minute, and right away when you come back to the browser tab. While
  the tab is in the background nothing is fetched, so a dashboard left open for days stays quiet. A refresh that
  fails no longer empties the page or repeats an error message every minute: what you last saw stays on screen.

### Fixed
- **After an update the browser no longer shows the old interface:** the server sent no caching rules for the
  interface, so the browser decided for itself how long to keep `index.html` — after an update to AIOPatcher you
  kept the old interface, or a half-loaded page, because the files it asks for no longer exist. Only reloading by
  hand with Ctrl+F5 helped. Pages of the interface are now always checked against the server, while the files whose
  name carries their version stay in the browser cache. Opening the dashboard again is enough from now on.
- **"Update now" on a Portainer stack shows the new image right away:** after a successful stack update you had to
  press "Refresh" yourself before the stack stopped being listed as outdated. The update now reads Portainer and
  asks the registry for the current digests before it reports the job as done, and looks again a few seconds later
  if the containers still report the old image. The job log says what it found.
- **A page no longer stops updating until you reload it:** since 0.18.4 pages drop answers that belong to a site you
  have since switched away from. In rare cases a page could end up treating its own answers as outdated and then
  showed nothing new — hosts, jobs, stacks and the other site-filtered pages — until it was reloaded.

### Upgrade notes
- Jobs that are already queued and have no maintenance window are cancelled 24 hours after they were created. If you
  queue jobs for hosts that stay offline for longer, pick a longer deadline — or "Never" — under Settings → General →
  "Jobs without a maintenance window".

## [0.18.4] - 2026-12-02

### Fixed
- **Cancelling a job at the moment the agent picks it up no longer loses its result:** "Cancel job" could mark a job
  as cancelled while the agent had already started it. The host was patched or rebooted anyway, but the server then
  refused the agent's result, so the job stayed "Cancelled" without its outcome and without a notification. Now
  exactly one side wins: either the job is withdrawn before the agent gets it, or the cancel is refused with "Only
  queued jobs can be cancelled" and the job runs to the end. The same applies when a scheduled job misses its
  maintenance window and when a patch plan is cancelled.
- **Cancelling a patch plan stops it reliably:** if you cancelled a run while the plan was just starting the next
  hosts, it could still queue patch jobs for them afterwards. Starting, continuing, approving and cancelling runs
  now take turns with the plan's own progress, and a manual start can no longer create a second run of a plan that
  its schedule starts at the same moment.
- **No more duplicate jobs from double clicks:** two requests at the same time (a double click on "Reboot" or
  "Update all", two people, or a patch plan and a person) could both queue a job for the same host, so a host could
  reboot twice in a row. The database now allows only one queued or running job per host; the second request gets
  "A job is already queued or running." Existing duplicates are resolved once during the update (see Upgrade notes).
- **Switching sites no longer shows data of the previous site:** when you picked another site (or a shared site of
  another instance) while a page was still loading, a late answer for the old selection could replace the new data.
  Overview, Hosts, Jobs, Patch plans, Rules, Security, Software, Monitoring, Backups, Stacks and Utilization now
  ignore answers for a selection that is no longer active. On the Software page, quickly changing the filters had
  the same effect and is fixed as well.
- **A cancelled container job no longer keeps the compose file:** cancelling a queued "save compose file" or "new
  stack" job left the file content, which can contain passwords, stored in the job. It is removed now.
- **An invalid certificate request no longer uses up the enrollment token:** a failed enrollment because of a broken
  key used to consume the one-time token, so you had to create a new install command.
- **Tasks the agent cannot start are answered:** if the agent could not read its policy.json or open an encrypted
  value sent over the public address, the task stayed without an answer until it was given up. The agent now reports
  it as failed with the reason. This needs the agent from this version; agents update themselves.
- **Security: the sign-in lockout also counts attempts made at the same time:** failed sign-ins sent in parallel
  were counted only once, so the lock after 5 wrong attempts could be avoided. Each attempt counts now. A two-factor
  code can also be used only once even if two sign-ins arrive at the same moment.
- **Security: site sharing invites:** wrong codes sent in parallel now all count towards the limit of 5, and an
  invite can be accepted only once even if two instances use it at the same time.
- **Security: passkey sign-in:** a sign-in request can be completed only once, also when it is sent twice at the
  same time.

### Upgrade notes
- The update adds a database rule that allows one queued or running job per host. If a host has several of them
  from before (only possible through the race described above), the update keeps the running one or the oldest
  queued one and marks the others as "Cancelled" (or "Failed" for an extra running job) with the note "Duplicate
  job on the same host".

## [0.18.3] - 2026-12-01

### Added
- **Choose which releases the distro upgrade check offers:** Settings → General has a new setting, "Releases for
  the distro upgrade check". The default is "Stable releases only (recommended)". "Including pre-releases" also lists
  Debian testing and the Ubuntu development release as the next release. They are marked "Pre-release" in the report
  and on the host page, and come with a note saying they are meant for test systems only. When you change the
  setting, every Linux host checks again on its next poll. Ubuntu development releases need an agent from this
  version; agents update themselves.

### Improved
- **policy.json now lists every setting the agent knows:** when the agent starts, which includes the first start
  after an update, it adds any setting missing from the host's policy.json and gives it its default value. On hosts
  that were set up with an older version you no longer need to know the names of newer settings (such as
  `allowContainerManagement` or `allowComposeEdit`) to find and change them. Values you set yourself stay unchanged,
  and so does anything else in the file. The lite agents for Windows and older Linux systems do the same for the
  settings they support. Behavior stays the same: the added values are the ones that already applied while they
  were missing.

### Fixed
- **The distro upgrade check no longer treats Debian testing as the next release:** on Debian 13 (trixie) hosts it
  offered "forky", which is still in testing, as if it were available. Now only releases that are out count, unless
  you include pre-releases. Results that were already stored are corrected right away; you don't have to wait for the
  next check or update the agents.

## [0.18.2] - 2026-12-01

### Improved
- **An approval now follows you through the whole dashboard:** whenever a patch plan waits for your approval, or a
  run is paused after a failure, a bar at the top of every page says so, names the plan and the group, and offers
  "Approve" right there. The Auto-patch entry in the navigation carries the number as well. Until now the reminder
  lived on the start page only, which is easy to miss if you rarely open Auto-patch - and until someone approves, the
  plan goes no further, not even in the next maintenance window. This is not about hypervisors: it covers every plan,
  every group and every host that waits for a person.
- The dot that marks running jobs sat on a navigation entry that no longer exists and never showed up. It is back,
  on Auto-patch.

## [0.18.1] - 2026-11-30

### Added
- **Distro upgrade report, and one button that checks every Linux host:** Reports now has two tabs, and the new
  "Distro upgrade" tab lists each Linux host with the release it runs, the release that would come next, and what
  stands in the way — hosts with blockers first, hosts that were never checked last. "Check all now" asks every
  Linux host for a fresh check instead of waiting for the daily one; the answers arrive over the next few minutes
  and the page keeps itself up to date. The report prints (browser → PDF) and downloads as CSV with the findings per
  host. As before it only reads: AIOPatcher never upgrades a release itself.

### Improved
- **A patch plan that waits for you now shows up on the start page:** a group can need your approval before it
  starts — the templates set that for Proxmox nodes — and a run can be paused by a failed host or a maintenance
  window that ran out. Both now appear in the "x things need you" card on the overview, with the plan and the group
  it is stuck on. If a single plan is waiting, you can approve it right there; otherwise the card takes you to the
  run. This is worth seeing: a waiting plan patches nothing further, and because its run stays open, the next
  maintenance window starts nothing either.

## [0.18.0] - 2026-11-30

### Added
- **"Remove old kernels" when installing updates (Linux/apt):** every Linux host keeps its replaced kernels, and the
  Security page counts their vulnerabilities even though the host can never boot them again. The install menu on a
  host and on the host list now has a "Remove old kernels" switch, and patch plans have one per group
  (Auto-patch → Plans). It is off by default. After the updates are installed, the agent removes the old
  `linux-image`, `linux-headers` and `linux-modules` packages (also `proxmox-kernel`/`pve-kernel`) and writes to the
  job log which packages went and how much space that freed. The running kernel and the newest installed one are
  always kept, meta packages such as `linux-image-generic` are never touched, and the agent simulates the removal
  first: if apt would touch anything but old kernels, it skips the clean-up and says so in the log. On a host whose
  kernel comes from somewhere else (an LXC container) nothing is removed.
- **The CVSS score next to KEV and EPSS:** every update and every entry on the Security page now shows the highest
  CVSS base score of its CVEs (0–10, red from 9, orange from 7, yellow from 4), so you can see at a glance how severe
  a pending update is. The value comes from the local NVD database, so it costs no extra request — it stays empty
  until the first full download of that database has finished (Settings → Local CVE database).
- **Distro upgrade readiness (Debian/Ubuntu):** a "Distro upgrade" card on every Linux host now shows which release
  would come next and what still stands in the way. Once a day the agent looks at held and half-configured packages,
  updates still pending in the running release, a pending reboot, free space in `/` and `/boot`, third-party package
  sources that still point at the old release, services that change major version with the release (PostgreSQL,
  MariaDB/MySQL, PHP-FPM, Samba as a domain controller) and — the classic reason a server does not come back — whether
  GRUB still has a valid install device. Blockers mean the upgrade would fail as it stands, notes mean someone has to
  decide first. "Check now" asks the host again right away. Ubuntu is asked with its own `do-release-upgrade -c`,
  Debian follows the release order, and a Proxmox host is pointed at the distribution's own upgrade guide instead of
  a release name. The check only reads: AIOPatcher never upgrades a release itself. The switch is "Check distro
  upgrade readiness" (Settings → Features & security), on by default.

### Improved
- **Dead package sources are switched off on their own (Linux/apt):** so far AIOPatcher could only disable a whole
  file under `/etc/apt/sources.list.d` in which every source was dead. A single dead entry — most often the
  installation DVD (`file:/cdrom`) that Ubuntu leaves behind in `/etc/apt/sources.list` — was shown on the host page
  as "permanently broken, please remove it yourself". At the next patch the agent now comments out exactly that
  entry and keeps a copy of the file in `/etc/apt/aiopatcher-disabled`, so one `cp` brings it back. The same applies
  to a file that still holds working sources: only the dead lines go. Sources of Debian, Ubuntu and Proxmox are
  never touched, and nothing happens unless "Disable broken package sources" is on and the host's agent allows it
  (`allowSourceFixes`).
- **The version below the menu is a link now:** the line that shows which AIOPatcher you are running opens the
  matching release on GitHub, so the release notes are one click away instead of a search for the repository. With
  the version check switched off the link goes to the repository itself.

### Upgrade notes
- Removing old kernels is a change to the system, so each host has to allow it as well: set `allowSystemChanges` to
  `true` in the agent's `policy.json` (`sudo aiopatcher-agent policy set allowSystemChanges true`). A host that does not
  allow it installs the updates as usual and notes in the job log why the kernels stayed.

## [0.17.3] - 2026-11-30

### Fixed
- **CVE matching no longer stops when one source is blocked:** CISA refuses its KEV feed to some servers (HTTP 403),
  and that single failure aborted the whole run — no update ever got its CVEs, the "Vulnerabilities" column stayed on
  "…" and Security kept counting 0. Every source is now asked on its own, so a blocked one only costs its own data.
  For KEV, AIOPatcher falls back to CISA's official mirror on GitHub when cisa.gov refuses the download, and
  Settings → Checks then reports "Only reachable via the mirror" instead of a failure.

### Upgrade notes
- Nothing to do: the first matching run starts half a minute after the server starts, then every 15 minutes. Packages
  listed as "new" stay without CVEs — they are not installed yet, so there is nothing to fix.

## [0.17.2] - 2026-11-25

### Improved
- **"Reclaim space" shows what it deletes, and you pick:** the dialog now checks the host first and lists every unused
  image (name and tag, size, when it was built; biggest first), the build cache (entries and size) and every unused
  volume (name, size, and the compose stack it came from). Tick single entries or a whole group; volumes are never
  ticked by default and come with a clear warning that their data is gone for good. Only what you ticked is deleted:
  right before deleting, the agent checks again and skips anything that is in use by then.
- **The compose editor opens right away:** the agent now reports a fingerprint of each editable compose file with its
  container report, and AIOPatcher fetches the content only when the file has changed, so the editor no longer waits
  up to 30 seconds. It shows how current the version is and has "Reload from host". The stored copies are encrypted
  (compose files often contain passwords), only admins get them, and they are deleted as soon as the host no longer
  allows compose editing, container management is turned off, or the host is removed.
- **Saving never overwrites someone else's change:** if the file was changed on the host after the editor opened it,
  saving is blocked with a note to reload, and the agent refuses to write it as well.

### Upgrade notes
- The new "Reclaim space" and the instant compose editor need the new agent (it updates itself).

## [0.17.1] - 2026-11-25

### Fixed
- **Host settings changed with `aiopatcher-agent policy set` show up right away:** the dashboard used to learn about
  them only with the next system data (up to 15 minutes), so e.g. "Container management is turned on in AIOPatcher but
  not allowed on this host" stayed after allowing it. The agent now reports a change within about a minute.

### Upgrade notes
- Needs the new agent (it updates itself). Until then, restarting the agent on the host has the same effect:
  `sudo systemctl restart aiopatcher-agent`.

## [0.17.0] - 2026-11-25

### Added
- **Inventory → Stacks shows your Docker hosts too:** besides Portainer, the page now lists the stacks of every Docker
  host with an agent, grouped like the Containers tab (a container without compose is a stack of its own). Each host
  has a heading that links to its Containers tab, and each stack shows its status, new images, "Update stack" and a
  link to the host. The key figures and "Only outdated" include these stacks; the site filter applies.
- **Manage containers (mini Docker manager), off by default and highly insecure:** admins can start, stop, restart
  and delete containers, take stacks down (compose down), reclaim space (unused images and build cache), edit a
  stack's compose file and create new stacks, right from the Containers tab and Inventory → Stacks. Every action asks
  for confirmation, runs as a job with a live log and is written to the audit log. Volumes are only deleted if you tick
  the extra box. Compose edits show a diff first; the agent checks the file with "compose config", keeps a backup and
  writes nothing if the check fails. A guide explains the risks: Getting started → Discover more → Manage containers.

### Improved
- "No Portainer connected" now only shows when there are neither Docker hosts nor Portainer. Otherwise a short note
  at the bottom says you can connect Portainer.

### Upgrade notes
- Container management needs three things: the new agent (it updates itself), the feature switch under Settings →
  Features & security → "Manage containers (mini Docker manager)", and on each host, as root,
  `sudo aiopatcher-agent policy set allowContainerManagement true`. Editing compose files and creating stacks also need
  `sudo aiopatcher-agent policy set allowComposeEdit true`; files are editable below `/opt/stacks` unless you set
  another folder with `policy set composeRoot <folder>`. The dashboard cannot change these host settings.

## [0.16.7] - 2026-11-25

### Improved
- **Each stack is its own card on the Containers tab:** every compose project, and every container started without
  compose, now gets a card with its name, status, number of containers, compose file, new images and "Update stack",
  with its containers listed below. Columns line up across all cards; on phones each container is shown as a compact
  row. Sorting (status, name, registry, CVEs) moved to a selector next to "Check again".

## [0.16.6] - 2026-11-25

### Improved
- **Update AIOPatcher from more places:** "Update now" is now also in the sidebar (under the version) and in
  Settings → General next to the version, not only on the overview. Without a server host that can run the update,
  Settings shows the command instead.
- **Check for a new version from the sidebar:** a refresh icon next to the version asks GitHub right away (admins).

## [0.16.5] - 2026-11-25

### Improved
- **Tidier stack rows on the Containers tab:** the number of containers now sits next to the compose file under the
  stack name instead of in the Image column, and "Update all" sits at the right edge, above the Update buttons.

### Fixed
- **Containers missing on the Containers tab:** depending on the Docker version, containers without a health check
  were left out entirely (on some hosts most of them). The agent now reports every container, running or stopped,
  with or without compose, health check or registry image. Updating a single container and app update scripts were
  affected the same way and work again too.

### Upgrade notes
- The fix is in the agent. Agents update themselves shortly after the server update; the full container list
  appears with their next container report (or right away with "Check again").

## [0.16.4] - 2026-11-25

### Added
- **"Update all" for containers:** the Containers tab of a host now has "Update all (n)", which updates every
  container with a new image in one job. The agent bundles them per compose project (one pull, one recreate).
  Containers that can't be updated from here (compose file missing, Portainer stack, no compose, own update script)
  are skipped and listed in the confirmation dialog.
- **Containers grouped by compose stack**, like Portainer: each stack gets a row with its compose file, the number of
  containers, how many run, how many have a new image, and "Update stack". Containers without compose are listed
  last under "Without compose".

### Improved
- **Stopped containers stay stopped when updated:** they get the new image but are no longer started by the update.
- **Hide basic steps you don't need:** under Getting started, the basics (site, host, patch plan, notifications) now
  have "Not needed" too. A skipped step counts as done, so the Getting started box in the sidebar goes away for good
  once the rest is set up. "Show again" brings a step back.

### Fixed
- **"Sync now" for the local CVE database** no longer shows "Unexpected end of JSON input"; the sync starts as
  intended. Error messages that only showed a status code (e.g. "Error 409") now show the actual reason.

### Upgrade notes
- "Update all" and "Update stack" with more than one container need the new agent; agents update themselves shortly
  after the server update.

## [0.16.3] - 2026-11-21

### Improved
- **"Continue" also gets past the end of the maintenance window:** with "Continue, report at the end", a run whose
  window ends no longer pauses (a paused run blocked every later window of the plan). It ends instead, reports the
  hosts it could not start, and the next window patches them. A patch freeze during the run no longer pauses it
  either; it just starts no further hosts.
- **All plan templates use "Continue, report at the end"**, including "Test host first", "Proxmox safe" and
  "Hypervisor with approval". Groups that need your approval still wait for it.

## [0.16.2] - 2026-11-21

### Added
- **Patch plans keep going when a host fails:** new setting "When a host fails" → "Continue, report at the end". A
  failed host stays marked, the remaining groups still run, and at the end the run reports "failed" with the number
  of failures (with the usual notification). The other choices, "Finish the group, then pause" and "Stop
  immediately", work as before. New plans use "Continue" by default.

### Upgrade notes
- Existing plans keep their setting. To let a plan continue past failed hosts, open it and choose "Continue, report at
  the end" under "When a host fails".

## [0.16.1] - 2026-11-20

### Improved
- **A shared site now looks like your own:** if the other instance shares "All pages read-only", every page shows
  that site exactly as it appears there: the full host page with all tabs (updates, metrics, software, containers,
  compliance, monitoring), Overview, Hosts, Utilization, Security (vulnerabilities, compliance), Auto-Patch (rules,
  jobs), Inventory (software, monitoring, backups, stacks) and Reports. Everything is read-only; on a host, the
  "Actions" button offers scan, patch and reboot as far as the share allows. Patch plans, network (IPAM) and the CVE
  search stay private to the other instance.

### Upgrade notes
- Both instances need this version. On the sharing instance, tick "All pages read-only" for the share
  (Settings → Sharing → "Change shared data"); with 0.16.0 on the other side you keep the previous, reduced view.

## [0.16.0] - 2026-11-20

### Added
- **Portainer integration: update Docker stacks from the dashboard:** add Portainer under Settings → Integrations with
  an access token (sent as X-API-Key; the token is stored encrypted, a self-signed certificate can be pinned). The new
  page Inventory → Stacks lists every stack per environment with its containers and images, and shows a blue badge
  when the registry has a newer image (checked the same way as host containers). **Update stack** pulls the images
  again and redeploys the stack through the Portainer API, like "Pull and redeploy" in Portainer: stacks from Git keep
  their branch and stored credentials, all others keep their stack file and environment variables. Each update runs
  as a tracked job with a log and is blocked during a patch freeze. Updating needs the Operator role and the switch
  "Program and container updates"; Kubernetes stacks are shown but cannot be updated. This is the way to update
  containers of Portainer stacks, whose compose files are not on the host.
- **Share more pages of a site:** when sharing a site you can now also allow "More pages, read-only: utilization,
  open vulnerabilities, installed software". The other instance then shows these under Utilization, Security and
  Inventory for your site, read-only. For an existing share, use Settings → Sharing → "Change shared data"; the
  other instance picks it up within 5 minutes. Rights cannot be changed this way.

### Improved
- **Shared sites stay selected across all pages:** a site another instance shares with you is now a regular choice in
  the site picker at the top. Overview, Hosts and Auto-Patch show that site (hosts, updates, jobs, actions) until
  you switch back with "My sites". Utilization, Security and Inventory show it too if the other instance shares
  "More pages"; otherwise, and on Reports, the page says so instead of quietly showing your own hosts.

### Upgrade notes
- "More pages" needs this version on both instances: the one that shares the site and the one that views it.

## [0.15.2] - 2026-11-20

### Fixed
- **Lite agent on Linux forces a reboot that did not happen:** as announced in 0.15.1, if the reboot after a patch job
  does not happen within 3 minutes, the lite agent on Ubuntu 16.04/Debian 9 now forces it (`systemctl reboot -i`, or
  `shutdown -r now` without systemd), at most twice, before it reports the job as failed. In 0.15.1 only the full agents
  and the Windows lite agent did this.

## [0.15.1] - 2026-11-20

### Added
- **Update the agent on selected hosts:** select hosts in the host list and choose **Update agent**. Outdated agents get
  the new version right away on their next check-in, without waiting for the interval, also after a failed attempt.
- **Preview of notification styles:** the channel dialog shows a sample message in the chosen style, roughly as
  Telegram, Discord, Slack, email or ntfy will show it, made by the same code that sends real messages.
- **Digest notifications:** under **Delivery** in the channel dialog, choose to collect messages for at most 15 minutes
  to 4 hours. Collected messages go out as one, once nothing new arrived for 10 minutes (all hosts have reported) or at
  the latest after the chosen time, grouped by event; the same update on several hosts becomes one line
  ("python3-jwt: vpn, pivpn, monitor"). Events marked **right away** still arrive immediately; preselected are the
  important ones such as KEV vulnerabilities, failed jobs, offline hosts and backup problems. The preview shows a sample
  digest in the chosen style, and webhooks get the single messages under `items`. Existing channels keep sending every
  message right away.

### Improved
- **VMs first, then the hypervisor:** in a patch plan, Proxmox hosts go last in their group, after all other hosts are
  done. A Proxmox host also waits while one of its mapped VMs is being patched, even by another plan, and a mapped VM
  waits while its Proxmox host is being patched. The waiting reason is shown on the run.
- **Windows reboots are now immediate and forced:** after a patch job the agent restarts Windows at once, no matter who
  is logged on or which programs are open (unsaved documents are closed without asking). If the reboot still does not
  happen within 3 minutes, for example because someone aborted it, the agent forces it again, at most twice, before it
  reports the job as failed. Linux agents force a pending reboot the same way. Applies to the full and the lite agent.

### Fixed
- The CI check failed on Linux because of a path in a new test; the release itself was not affected.

## [0.15.0] - 2026-11-19

### Added
- **Notification styles per channel:** choose **Short** (title and link), **Standard** (as before), **Detailed** (plus
  host, site, event and time) or **Rich**, the service's own formatting: Telegram with a bold title and an "Open in
  AIOPatcher" button, Discord embeds colored by severity, Slack cards with a button, HTML emails with a text version,
  ntfy with Markdown and a tap action. **Send test** shows the chosen style with sample details. Webhooks always get
  every field (now also host, site and event name).

### Fixed
- **Links in notifications and invites use your public address:** with a dashboard address set under
  Settings → Public access (e.g. `https://patch.example.com`), messages and user invitations now link there instead of
  `https://<server-ip>:9443`.
- **No more false alarms for login consoles after a reboot:** services that only run while someone is logged in or
  switched to a console (`getty@tty6`, `serial-getty@…`, `user@…`, sessions, and Windows per-user services like
  `CDPUserSvc_1a2b3`) are no longer reported as missing.
- **Windows hosts stayed offline after a reboot that did not happen:** the agent asked for the reboot without
  forcing programs to close. When a program blocked it, Windows stopped the agent service but did not restart, and
  nothing started the agent again. The reboot now closes blocking programs, and a scheduled task
  (`AIOPatcherAgentWatchdog`, SYSTEM) starts the agent service again within 5 minutes if it is not running. The agent
  creates that task itself on start; uninstalling removes it. The lite agent's task also checks every 5 minutes.

### Upgrade notes
- A Windows host that is offline right now needs its agent started once by hand (`Start-Service AIOPatcherAgent`)
  or a reboot. To stop the agent for good, disable the task `AIOPatcherAgentWatchdog` as well.

## [0.14.6] - 2026-11-19

### Fixed
- **Installations made with the setup script never looked for new versions:** the GitHub repository for the version
  check was missing in the generated configuration, so neither the update notice nor **Check now** ever found a new
  release (and **Check now** wrongly said "up to date"). The official repository is now the default; set
  `AIOPatcher__UpdateCheckRepository` to an empty value to turn the check off. **Check now** says clearly when it cannot
  check.

### Upgrade notes
- Servers installed with the setup script get this version once by hand (`sudo aiopatcher-update`); after that the
  update notice and **Update now** work.

## [0.14.5] - 2026-11-19

### Improved
- **Add the rest to a group:** next to **All other hosts** in the plan editor, **Add the rest** puts every host that is
  not in a plan yet into the group's selection, so you see them in the list and can remove single ones, without turning
  the switch on. Unlike the switch, new hosts do not join automatically.
- **Host names with their site:** with more than one site, host pickers (patch plans, exclude host, compliance
  baselines, quick plan, VM mapping) show the site next to the name, e.g. **pbs · Homelab**, so hosts with the same name
  can be told apart.

### Fixed
- **Saving a patch plan failed with "An error occurred while processing your request":** changes to an existing plan
  were not saved (error 500, "FOREIGN KEY constraint failed" in the log). Editing plans works again.
- **Check now really checks:** the button could show an old result when the automatic check had run shortly before,
  so a new version did not show up. It now always asks GitHub (only double clicks within 10 seconds are skipped) and
  says which version GitHub reports as the latest. A refused request (GitHub limit) is named as such.

## [0.14.4] - 2026-11-19

### Added
- **Hypervisors on the overview:** a **Hypervisors** card lists your Proxmox hosts (found automatically) with their
  pending and security updates, reboot status and how they are patched (plan, excluded or no plan), with
  **View updates** per host.
- **Plan template "Hypervisor with approval":** only the Proxmox hosts, checked on Sundays; the updates are shown and
  installed only after you approve them, without a reboot. The overview card offers it while a hypervisor has no
  plan. Selecting an excluded host in a plan lifts its exclusion.

## [0.14.3] - 2026-11-19

### Added
- **Check for a new version right away:** Settings → General has a **Check now** button next to the version. It asks
  GitHub immediately (at most once a minute) and shows when it last checked; a new version appears as a badge and in
  the update notice on the overview.

## [0.14.2] - 2026-11-19

### Improved
- **Excluded hosts at a glance:** below the patch plans a card **Not patched automatically** lists every excluded
  host with **Assign automatically again**, and **Exclude host** adds more. It has no schedule, so it can never patch
  them by accident. Two or three plans now fill the full width instead of leaving an empty column.

### Fixed
- **"Remove from all plans" now really removes a host:** before, a host stayed in a plan when a rule (tag, site) or
  **all others** picked it up, so e.g. the Proxmox host kept getting automatic updates. Now it is excluded from every
  plan, rules included, and its plan card says **excluded**. **Assign automatically again** on the host lifts that;
  assigning it to a plan does too. Excluded hosts no longer count as "without a plan" in the overview.

### Upgrade notes
- Hosts you removed from all plans before this version are not excluded yet: on the plans page use **Exclude host**
  (or on the host **Change plan → Remove from all plans**) once more.

## [0.14.1] - 2026-11-19

### Added
- **See each host's local policy:** the agent now reports its `policy.json` with the system data. Host → Settings shows
  a **Local policy** card with every value and the command to change it on the host. The host list shows only what
  differs from the default as small badges: orange where the host restricts AIOPatcher (e.g. **Security only**,
  **No reboot**), blue where it allows more than the default (e.g. **System changes**, **Server update**). The
  dashboard still cannot change the policy; it only shows it. Lite agents report the values they know.

### Improved
- **New versions show up faster:** AIOPatcher now checks GitHub for a new release every 15 minutes instead of once a
  day, so the update notice (and **Update now**) appears shortly after a release.
- **More intervals in the settings:** under Settings → General → **More intervals** you set how often AIOPatcher
  measures utilization, collects system data, container status, software and compliance, the state of monitoring
  clients, queries Proxmox backups/PBS and OPNsense, syncs shared sites and looks for a new version. Each has a
  sensible default and a lower limit; changes apply right away without a restart.

### Upgrade notes
- The local policy appears once a host runs the new agent (agents update themselves). Until then its card says the
  agent does not report it yet.

## [0.14.0] - 2026-11-19

### Added
- **Getting started:** a new page that guides you through the basics (site, first host, patch plan, notifications)
  and shows what else AIOPatcher can do under **Discover more**: public access, passkeys, compliance templates,
  integrations, monitoring clients, backup checks, updating AIOPatcher by click and SSO, each with its status and one
  button. Steps you don't need can be hidden with **Not needed** (remembered per user). The checklist in the sidebar
  now shows the progress and links to the page.
- **Update recipes for apps with their own update script:** when the agent finds mailcow: dockerized, the containers
  tab shows **Update via mailcow update.sh** instead of updating single containers. The agent runs
  `./update.sh --force` in the mailcow folder with a live log and then checks that all mailcow containers run again.
  Recipes are small JSON files in the repository, so the community can add more apps (see the README section
  "Container update recipes").
- **Site picker in the header:** with more than one site, choose a site at the top and every page shows only its
  data: overview, hosts, utilization, security, compliance, patch plans, rules, jobs, software, monitoring, backups
  and reports. **All sites** stays the default. The choice is kept in the browser and in the address (`?site=`), so
  links you share open the same view. On phones it is the building icon next to the theme switch. The separate site
  fields on Hosts and Reports are gone; IPAM uses the chosen site. The list endpoints of the API accept the same
  optional `siteId` parameter.
- **Share a site with another AIOPatcher instance:** under Settings → Sites, **Share** creates an invite for one
  site: a link (send it by email or chat) and a code (send it another way). Your colleague pastes both into their own
  instance under **Add shared site**, whenever it suits them; after 5 wrong codes the invite is invalid. The site then
  shows up in their dashboard under **Shared with me** (also in the site picker) with hosts, pending updates, reboot
  status and jobs, synced every 5 minutes. When sharing you choose once what they may do (view, scan, patch, reboot)
  and which extras they see (update list, job logs); this cannot be changed later, only ended under
  Settings → Sharing. Actions from the other instance run like your own jobs: your feature switches and each host's
  `policy.json` still decide, firewall/SSH/user changes and settings are never possible, and every job shows who
  started it (`peer:<instance>/<user>`) in the jobs and audit log on both sides. Notifications for a shared site can
  be chosen per channel; the new event **Site sharing** tells you when an invite is accepted or burned, the share
  ends or the other instance starts a job.
- **Map VMs to hosts by hand:** under Settings → Integrations, **Map** opens a table of all VMs and containers
  (Proxmox) or servers (Hetzner Cloud) of the integration. Pick the host for each one (with search), move a wrong
  automatic mapping to the right host or **Unlink** it. A badge shows whether a mapping is **auto** or **manual**,
  and **Not mapped** shows what is still missing. Mappings whose VM no longer exists are listed as **not found**, so
  you can remove them. A VM always belongs to one host only.
- **See where a mapping points:** the host list shows a small badge such as **pve · VM 131** or
  **hetzner · Server 4711** for every mapped host (the tooltip names the integration and whether it is auto or manual).
  On Utilization the Proxmox guests show their host and a **manual** badge; guests without a host now say **no host**
  instead of "not enrolled". For admins the badges, the **Map** button next to each Proxmox cluster and the
  integration name on the host page lead straight to the mapping table of that integration.

### Improved
- **Auto-map respects your choices:** mappings you set or removed by hand (in the new table or on the host page) are
  no longer touched by **Auto-map**, and it never gives a VM that already has a host to a second one.
- **Setup uses the release image:** `setup.sh` now pulls the prebuilt image from GitHub (ghcr.io) instead of building
  it on the server. No 10-15 minute build, 2 GB RAM is enough, and `aiopatcher-update` brings releases only.
  Building it yourself is still possible with `--build` (forks, own changes, arm64).
- **Quick start rewritten:** the three ports, the typical layouts (internal, behind your existing reverse proxy,
  standalone) and a worked example with Cloudflare, OPNsense and Nginx Proxy Manager, including common mistakes.
- **Add host: one command for inside and outside.** With a public address set up (Settings → Public access) there is
  no longer a choice between "In the network / via VPN" and "Outside (cloud)": the command tries the server directly
  first and falls back to the public address, just like the agent does later.
- **Add host: local policy in the dialog.** Choose right there what the new host allows: all or only security updates,
  reboots, firewall/SSH/user changes and monitoring clients; under **More options** also automatic updates, program
  and container updates, broken package sources, app update scripts, agent self-update and updating the AIOPatcher
  server. The installers take the values with `--policy KEY=VALUE` (Linux) and `-Policy 'KEY=VALUE,...'` (Windows).

### Fixed
- **Windows install failed since 0.10.0** with "[System.String] does not contain a method named 'ComputeHash'": a
  variable in `install.ps1` overwrote the `-Sha256` parameter. Installing and updating the Windows agent works again,
  directly and through the public address.

### Upgrade notes
- Windows hosts whose installation failed with the "ComputeHash" error: update AIOPatcher first, then run the
  install command from **Add host** again.
- Existing installations keep building locally. To switch to the release image, run the setup again and choose
  "Release from GitHub" at the image question.
- Update recipes need the new agent (it updates itself) and must be allowed on each host once:
  `sudo aiopatcher-agent policy set allowUpdateRecipes true`. Until then the notice shows this command instead of the
  button. Single containers of a mailcow project can no longer be pulled one by one.
- Site sharing is off by default. The instance that shares turns on **Share sites** (Settings → Features) and needs
  an external dashboard address (Settings → Public access), because the other instance connects to its dashboard.
  Both instances need this version.

## [0.13.0] - 2026-11-19

### Added
- **Update AIOPatcher from the dashboard:** enroll the server host as an agent and allow it once with
  `aiopatcher-agent policy set allowServerUpdate true` (or `install.sh --allow-server-update`). The update notice then
  has an **Update now** button: the agent runs `aiopatcher-update` with backup and automatic rollback, and the result
  shows up in the job once AIOPatcher is back. Only for installations made with the setup script.

### Improved
- The update notice now shows `sudo aiopatcher-update` for setup installations and the compose commands as a fallback.

### Upgrade notes
- The button needs this agent version on the server host; agents update themselves. Updating to 0.13.0 itself still
  works the usual way (`sudo aiopatcher-update`); the button is available from the next release on.

## [0.12.1] - 2026-11-19

### Added
- **Proxmox VE backup jobs** under **Inventory → Backups**: every backup job from Datacenter → Backup with schedule,
  target, which guests it covers and the next run. Turn on **Check backup jobs** under **Settings → Features &
  security** to also see guests that are in no backup job and failed backup runs of the last 7 days; both are reported
  with the **Backup problem** notification. Off by default, then AIOPatcher only shows the jobs.

## [0.12.0] - 2026-11-19

### Added
- **Proxmox Backup Server:** new integration under **Settings → Integrations** (read-only API token). **Inventory →
  Backups** shows datastore usage with the estimated full date and garbage collection, failed tasks of the last 7 days,
  and for every VM, container or host when the last backup ran and whether it was verified. The new notification
  **Backup problem (Proxmox Backup Server)** reports failed tasks, datastores that are almost full or unavailable, and
  backups older than 48 hours.
- **Host page:** a short line under the host name shows at a glance where Wazuh and Checkmk report to, e.g. *Wazuh active: 10.0.0.20:1514*, or whether a client is disconnected, stopped or not installed. Below it you see the client's error and the last action that failed or is running (with a link to the job); a failed client also shows up in the host's hints instead of "All good, nothing to do here right now."
- **Install command:** new options `--allow-monitoring-changes` (`install.sh`) and `-AllowMonitoringChanges` (`install.ps1`), also for lite agents. **Add host** has switches for both permissions and presets them when the matching features are on, so new hosts are allowed right away.

### Improved
- **Proxmox integration:** the API token format (`user@realm!token-id=secret`) is now shown prominently above the token field. Entering only the secret is caught right away with an explanation instead of failing later with error 401, and a 401 from Proxmox explains the format too.

## [0.11.0] - 2026-11-19

### Added
- **Monitoring clients (Wazuh, Checkmk):** AIOPatcher installs, updates, reconfigures and uninstalls the Wazuh and
  Checkmk clients on your hosts, on Windows and Linux, including legacy clients on old systems. Add a Wazuh manager or a
  Checkmk site under **Settings → Integrations → Monitoring targets** (per site or for all hosts). **Inventory →
  Monitoring** shows every host's client (matches, other target, outdated, disconnected, not installed) and points
  them to a new manager or site in one go, after testing on one host first. Before every change the agent backs up the
  configuration and restores it if the client does not connect afterwards. The Wazuh manager and the Checkmk site
  themselves are not managed.
- Packages come from the AIOPatcher server: Wazuh from packages.wazuh.com in the manager's version (checked against
  Wazuh's checksum, held so normal patching does not upgrade it past the manager), Checkmk from the site itself.
- Notification **Monitoring client disconnected**.

### Upgrade notes
- Everything is off by default: turn on **Manage monitoring clients** under **Settings → Features & security**, and
  allow it on each host with `aiopatcher-agent policy set allowMonitoringChanges true`.
- Agents need this version; they update themselves. Lite agents (Ubuntu 16.04, Debian 9, Windows Server 2008 R2,
  Windows 7) need the install command run again.
- Choose the new notification for your channels under **Settings → Notifications**.

## [0.10.0] - 2026-11-19

### Added
- **Container status:** The Containers tab of a host now also lists stopped containers and shows whether each one is
  running, stopped (with exit code and since when), restarting or unhealthy.
- **Notification "Container stopped or unhealthy":** sent when a running container stops or its health check turns
  unhealthy. One-off containers that exit cleanly without a restart policy are not reported. Choose it for your
  channels under **Settings → Notifications**.
- **Vulnerabilities in container images:** The agent reads the package list of each image (Debian, Ubuntu and Alpine
  based) and the server matches it with OSV like the packages of a host. The new **CVEs** column shows relevant
  vulnerabilities (actively exploited or EPSS of 5 % or more); a click lists them. New actively exploited ones are
  reported with the *Actively exploited vulnerability (KEV)* notification. Nothing is run inside the containers.
- **Self-built images:** For Compose services with `build:`, AIOPatcher reads the Dockerfile and checks its base image
  against the registry (*New base image*); **Rebuild** builds the image on the current base image and recreates the
  service.

### Improved
- Images that come from no registry are shown as *built locally* instead of failing the registry check.

### Upgrade notes
- Agents need this version for container status, image vulnerabilities and self-built images; they update themselves.

## [0.9.2] - 2026-11-19

### Added
- **Limits of the API key:** **Settings → AI** shows the rate limits of your Claude or ChatGPT key (requests, input and
  output tokens: how much is left and when it refills), read from the provider's responses. Credit and spend limits are
  not available to normal API keys and are still only shown in the provider's console.
- **Recent requests:** Every request to the AI is listed with purpose, host, model, number of packages, input and
  output tokens, duration and result. Single requests are kept for 90 days.

### Improved
- **Rate limits no longer cause errors:** When the key hits its rate limit, summaries pause until the limit refills and
  then continue automatically, instead of marking packages as failed for 6 hours.

## [0.9.1] - 2026-11-19

### Improved
- **AI summaries use far fewer requests:** Packages are bundled into one request per 25 packages instead of one
  request each, so 100 new updates now take about 5 requests instead of 101. Short changelogs (e.g. "New upstream
  release") are shown as they are and not sent to the AI at all. Failed summaries are retried after 6 hours instead
  of after every scan.
- **Token usage under Settings → AI:** A new card warns how many tokens summaries use and shows requests, input and
  output tokens of the last 30 days as reported by the provider.

## [0.9.0] - 2026-11-19

### Added
- **AI summaries of release notes:** Under **Settings → AI** connect Claude, ChatGPT or a local model (Ollama,
  LM Studio, vLLM or another OpenAI-compatible API). New updates are then summarized automatically after each scan:
  1 to 3 sentences per package in the release notes window, and **What do these updates bring?** for the whole host
  above the update list. Only package names, versions and changelog texts are sent, no host names or addresses;
  **Test connection** checks the setup before saving.
- **Update history on patch jobs:** The page of a patch job lists the updates that were pending when it started,
  whether they were installed, with summary and release notes.

### Improved
- **Release notes are fetched for all pending updates automatically**, not only right after a scan: missing ones
  are fetched whenever the agent reports (every 15 minutes, after agent updates). They are stored permanently instead
  of only in memory, so they survive server restarts and stay available after installation.

## [0.8.8] - 2026-11-18

### Added
- **Update all agents at once:** When agents are older than the server, the Hosts page shows **Update agents (n)**.
  It offers the update to all of them on their next poll instead of waiting; agents that cannot update themselves
  (e.g. the lite agent) are skipped and the host page shows why.
- **Agent rollout speed:** Under **Settings → General → Scan and update intervals** you choose how quickly agents are
  offered a new version: every 15 minutes up to every 24 hours (default 6 hours, as before).

## [0.8.7] - 2026-11-18

### Added
- **Passkeys:** Sign in with fingerprint, face recognition, device PIN or a password manager instead of password and
  code. Add passkeys under **My account → Passkeys**, then use **Sign in with a passkey** on the sign-in page.
  Password and code keep working as a fallback. A passkey works for the name you opened the dashboard with (e.g.
  `patch.example.com`); browsers require a name (not an IP address) and a trusted https certificate, for example
  through your reverse proxy or after importing the AIOPatcher CA. Inviting a user again removes their passkeys.
- **Release notes for updates:** An *i* next to each pending update shows what it fixes or changes. On Linux these
  are the package's release notes from `apt-get changelog` (Debian, Ubuntu and Proxmox, also with the enterprise
  repo), limited to what is new since the installed version. The agent fetches them right after each scan, so they
  usually open instantly. For Windows updates the *i* opens the KB article at Microsoft.

### Upgrade notes
- Release notes need the new agent version; agents update themselves as usual. The lite agent for very old systems
  does not support them.

## [0.8.6] - 2026-11-18

### Improved
- **Agent install scripts in English:** The Linux and Windows install commands from "Add host" now report in English
  (checks, enrollment, re-enrollment on a server change, uninstall, self-test), and the comments in the install scripts
  and lite agents are English too. Nothing changes in how they work.

## [0.8.5] - 2026-11-18

### Added
- **Adjustable scan intervals:** Under **Settings → General → Scan intervals** you choose how often agents look for
  new updates and how often the server checks the registry for new container images: every 1, 2, 3, 6, 12 or 24 hours
  (default 6 hours, as before). Each host can use its own values under **Host → Settings → Scan interval**, e.g.
  every hour for a Docker host; the card also shows when the last scan ran and when the next one is due. If an image
  runs on several hosts, the shortest interval applies.

### Improved
- **Documentation in English:** README, server setup, reverse proxy guide and architecture notes are now in English,
  as are the comments in `docker-compose.yml`, `.env.example` and the Portainer app template. The roadmap is up to
  date again.
- **Setup and update scripts in English:** `setup.sh` and `aiopatcher-update` now ask and report in English, and the
  configuration files they generate carry English comments. Answering "j"/"ja" still works.
- **Utilization tidied up:** "Current", "Disks" and the three charts below share the same three columns, so their
  edges line up. Hosts with many mount points (e.g. ZFS datasets on Proxmox) show the disks card two columns wide
  with the entries side by side instead of one long list that pushed the charts far down.
- On the Utilization page, host cards and Proxmox nodes now fill the full width in equal columns instead of
  stopping short of the right edge on wide screens.
- Cards side by side (settings, plans, sites, integrations, notifications, utilization) are equally high per row, so
  their bottom edges line up; Settings → General has no empty gap next to the cards anymore.

### Fixed
- Utilization: the 7-day charts showed scattered dots instead of a line and area, because every data point was
  treated as a gap.
- Setup script: answering a choice with "y", "ja" or anything other than the listed numbers silently skipped the
  firewall setup. Choices now also accept the value itself or y/n and ask again on invalid input.

## [0.8.4] - 2026-11-18

### Improved
- **Authenticator code in one field:** At sign-in, first-time setup, invitations and password changes, the 6-digit
  code now goes into a single field instead of six boxes. Password managers such as Bitwarden, 1Password or KeePassXC
  can fill it in reliably; spaces and dashes in a pasted code are ignored.

## [0.8.3] - 2026-11-18

### Added
- **Agent updates at a glance:** The facts card on the host page shows whether the agent is up to date, when the update
  will arrive, whether it is running right now, has failed, or why none is possible (e.g. lite agent, self-update
  turned off, no build for the architecture, server cannot sign). **"Update now"** offers the update on the next poll
  instead of waiting up to 6 hours, and lifts the block after a failed attempt.
- The host list marks hosts with an outdated agent ("Agent 0.6.2") or a failed agent update.

## [0.8.2] - 2026-11-17

### Improved
- **Moving an agent to a new server:** Running the install command from the new dashboard on a host that is still
  enrolled with another AIOPatcher server now re-enrolls it automatically (new key, new certificate, new CA) instead of
  silently staying connected to the old server. The local `policy.json` is kept, a pending job result for the old
  server is discarded. Applies to Linux and Windows, including the lite agent.

### Upgrade notes
- The detection is part of the install script the server delivers: it works as soon as the new server runs this
  version; nothing needs to be updated on the hosts first.

## [0.8.1] - 2026-11-17

### Improved
- **New style guide, more compact and consistent:** Tighter cards and tables, and colors mean the same everywhere
  (e.g. "Reboot required" is always yellow, queued is gray, available updates are blue).
- **Utilization like Proxmox:** "Current" (CPU, RAM, swap, uptime, load) and "Disks" as narrow cards with rows stacked
  instead of bars across the whole screen; tables show short bars with the value next to them.
- **All pages reworked to the style guide:** consistent card titles, equal spacing, badges in tables and lists the same
  size (e.g. KEV and "accepted" look alike everywhere), tables in cards with a header row, main actions as gradient
  buttons, small row actions. Errors while loading lists (users, sites, API tokens, integrations, notifications,
  reports) now show as a notice in place; empty results show an empty state.
- Host page: the compliance tab no longer has a double border. Rolling out a firewall rule set is shown in red as a
  risky action.
- Host, job, run and plan pages share the same header (back link, title with status, metadata, actions on the right);
  main actions in dialogs look the same everywhere.

### Fixed
- The back link at the top of host, job, plan and run pages was clickable across the whole screen width; now only the
  text itself is. A run leads back to Auto-patch.

## [0.8.0] - 2026-11-17

### Added
- **Public access for hosts outside your network (cloud):** The server runs internally; hosts on the network or via
  VPN connect directly as before. Hosts outside reach it through a public address on your own reverse proxy. Set it up
  under **Settings → Public access**: a wizard with ready-made configuration for nginx, Caddy, Nginx Proxy Manager,
  Traefik, Cloudflare Tunnel and port forwarding on OPNsense, plus a test command whose result is shown live (also
  behind Cloudflare). Optionally the dashboard under its own name as well.
- Safe even through third-party proxies: every agent request is signed, every server response is signed, and secrets
  such as new passwords are encrypted for the agent only. Whoever controls the proxy cannot trigger anything.
- Agents know both addresses, try the internal one first and fall back to the public one automatically. The host page
  shows when a host is connected through the public address.
- **Add host → "Outside (cloud)":** install command for hosts with no route into the LAN; script and agent are verified
  against checksums contained in the command.

### Improved
- Release pages now show release notes instead of only the installation guide.
- Documentation: container updates and the `allowAppUpdates` policy (which also applies to containers) are described.

### Upgrade notes
- New proxy port **8080** (HTTP, `AIOPATCHER_PROXY_PORT`, 0 = off): expose it on the LAN only, it is the target for
  your reverse proxy. It only answers once a public address is set up in the dashboard.
- Agents need this version for the fallback; they update themselves as usual and learn the address on their next
  poll. The lite agent for very old systems still connects directly only.
- The setup script now always suggests internal operation (dashboard directly on 9443).

## [0.7.2] - 2026-11-17

### Added
- **Compliance baselines (desired state):** named baselines for SSH/RDP settings, users (must exist, must be admin,
  must not be active, only these admins), SSH keys per user and firewall rule sets. Like patch plans, they apply to
  selected hosts, tags, sites or "all others". Deviations are shown per host as desired/actual, "Align" starts a job in
  a safe order (admins only, and only if the host allows `allowSystemChanges`). Templates: "Hardened Linux server",
  "Relaxed homelab", "Windows standard".
- **Update containers with one click:** For Docker Compose containers with a new image, the agent pulls the image and
  recreates only that service (`pull` + `up -d --no-deps`), then checks that it is running again. Portainer stacks,
  `docker run` containers and missing compose files are detected and explained.
- **Quick plan:** create a patch plan without the editor – pick hosts, security only or all updates, reboot yes/no,
  daily or a weekday, time. On the patch plans page, in the template picker and on the host page.

### Improved
- **Home page:** three equal cards at the top (what needs you, next maintenance windows, recent jobs), below them small
  host tiles with CPU, RAM and storage side by side.
- **Utilization per host:** current values stacked (like Proxmox) and disks in two half-width cards; the history charts
  use the full width.
- The feature switch is now called "Program and container updates".

### Fixed
- Security → Compliance: the "Overview" and "Firewall rule sets" tabs jumped to "Vulnerabilities".

### Upgrade notes
- Container updates need the "Program and container updates" switch, plus `allowAppUpdates: true` and
  `allowPatch: All` in the host's `policy.json`.
- Agents get the new version through self-update; only then do they report the compose origin of containers and the
  fingerprints of SSH keys.

## [0.7.1] - 2026-11-17

### Added
- **Accept vulnerabilities:** per host, for all affected hosts or everywhere, for a limited time (30/90/365 days) or
  permanently, with a reason. Accepted vulnerabilities are hidden and not counted.
- **"Check if fixable"** for vulnerabilities without an update: re-matches immediately and tells you per host whether
  it is a false positive, whether the distribution has published a fix (then starts a scan) or whether there is no fix
  yet.
- Containers: "Check again" queries the registry immediately, and shows when they were last reported and checked.

### Fixed
- **CVE false positives on Debian/Proxmox:** Libraries such as `libldb2` (from the Samba source package) were checked
  with their own version number instead of the Samba version and were considered vulnerable to ancient Samba CVEs.
  Matching now uses the version of the source package.
- Containers kept showing "new image" after an update: all digests of an image are now compared, and containers are
  reported more often (every 30 minutes and after every scan).
- Self-built images showed a wrong version (e.g. 0.1.33); they now take the version from the release tag.
- Home page: maintenance windows and recent jobs sat lost in a right-hand column.

### Upgrade notes
- For exact CVE results, update the agent (self-update); until then older agents are estimated as well as possible.

## [0.7.0] - 2026-11-17

### Added
- **New interface:** navigation condensed into eight areas (Overview, Hosts, Utilization, Security, Auto-patch,
  Inventory, Reports, Settings); related pages are tabs, old addresses redirect. Settings with a side menu.
- **Patch plans** replace sequences and per-host auto-patch: groups in order, members by selection, tag, site or "all
  others", pause between groups, snapshot, backup check, approval. Templates: Homelab weekly, Security daily, Test host
  first, Proxmox safe.
- **Setup wizard** (site, host, plan, notification).
- Home page with to-dos, host cards with utilization, next maintenance windows and recent jobs; host list with
  CPU/RAM/disk bars; host page with tabs.

### Upgrade notes
- Existing per-host auto-patch settings are moved into patch plans automatically on first start.

## [0.6.2] - 2026-11-17

### Added
- **Utilization:** CPU, RAM and storage of hosts and of Proxmox guests (even without an agent).
- **Check services and containers after reboots:** whatever ran before and is missing afterwards is shown and reported.
- Switch the hosts' automatic updates (unattended-upgrades, Windows Update) from the dashboard.
- A `docker-compose.yml` with `.env` for Docker Compose and Portainer, plus a Portainer app template.
- Version at the bottom of the navigation.

### Improved
- Container list sortable, wide screens used better, SSO and check pages in two columns.

### Fixed
- The agent starts immediately under systemd instead of after more than 90 seconds.

## [0.6.1] - 2026-11-17

### Fixed
- The container hands `/data` to the service user itself (no manual `chown` anymore).
- Uptime is correct immediately after a reboot.

## Older versions

See the Git history.
