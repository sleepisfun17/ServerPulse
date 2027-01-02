# Changelog

## [Unreleased]

## [3.10.0]

- New: Wake-on-LAN for monitored computers. Signed-in administrators see a **Wake** button on offline computer cards and the detail header whenever a MAC address is saved. New Agents automatically report their physical Ethernet MAC address so the Hub learns it without manual entry (and never overwrites a MAC you set under **Manage > Computers**).
- New: Wake-on-LAN for agentless devices (such as a household PC, NAS or Linux server) under **Manage > Wake-on-LAN**. Add a device with its name, MAC address and an optional IP address or host name for live On/Off status; these devices appear in a **Wake-on-LAN** panel on the overview and never raise downtime alerts.
- The Hub sends standard UDP magic packets (port 9) across active physical LAN subnets (or an optional broadcast IP per device), with a brief cooldown and faster On/Off polling right after waking a device.
- Update the Hub first, then the Agents if you want automatic MAC address learning. New Agents keep reporting to older Hubs (stepping down to schema 5 or 4).

## [3.9.1]

- Dashboard navigation: added top-level links (**Overview**, **Alerts**, **Power**) in the header, an empty-state guide when no computers are monitored yet, and a time range picker above the network check charts on the overview.
- Fix: on phones, the Display menu popover and wide dropdown menus no longer clip off the screen edge, and the alert bell on computer cards no longer overlaps the "Last seen" timestamp.
- Fix: **Manage > Alert levels** now arranges its six percentage and temperature fields in an even grid, and background refreshes in **Manage** no longer clear unsaved input while you are typing.
- Fix: **Manage** now confirms saves, disables buttons while a request is in flight, validates empty password changes, and supports arrow-key navigation across its tabs.
- Polish: chart tooltips now follow the light theme across all charts, offline computer cards dim their usage bars, dialogs close on backdrop click, `<details>` panels expand and collapse smoothly, and all controls respect `prefers-reduced-motion`.
- Only the Hub needs updating.

## [3.9.0]

- New: power use. The overview shows how many watts your computers use now and the energy of today and the last 30 days. **Open power use** charts 7 days, 30 days or 12 months, for all computers or one, split into processor, graphics card and the rest. A computer's own page gets a Power tile and chart.
- New: costs. Set the price per kWh and the currency under **Manage > Power**, and a different price for a computer in another place or on another plan. When a price changes, past days keep the old one unless you choose otherwise. Basic fees and prices that change with the time of day are not included.
- The Agent reads processor power from the energy meter of Windows, without a driver, and graphics card power as before. Not every computer has these meters, and virtual machines usually have none; such a computer is named instead of shown as 0 W. Fans, drives, the motherboard and the like have no meter: enter an estimate per computer, or leave it out.
- Energy is recorded from this update on and kept for five years (`Hub:History:PowerDays`).
- Update the Hub first, then the Agents. A new Agent keeps reporting to an older Hub, without processor power.

## [3.8.0]

- New: finished alerts are kept for one year instead of the last 100. **Open full history** on the overview lists them by day, with filters for the computer or network check, the type and the period (7 days to 1 year), and totals: how many alerts, how long together and the longest one. Your existing entries are taken over.
- New: administrators can edit an entry. Add a note such as "Router restart", mark it as **expected** so that it is left out of the totals, or remove it. One change can include every alert that started within 5 minutes, because one cause often raises several.
- New: **Pause alerts** for 30 minutes, 1 hour or 2 hours, for the network checks, one computer or everything. Checks and charts go on, nothing is sent, and what begins and ends in that time is recorded as expected. A problem that is still there at the end is reported as usual.
- New entries also show the highest reading and its limit, or how many connection attempts failed.
- Change how long alerts are kept with `Hub:History:AlertDays` (default 365).
- Only the Hub needs updating. If you go back to an older Hub, it starts with an empty alert history; the entries stay in the database for the next update.

## [3.7.2]

- **Security:** the Agent no longer unpacks files into the Windows temp folder when it starts. On Windows versions where the temp folder of the system account is `C:\Windows\Temp`, which every user can write to, someone signed in to that computer could have put their own library there and had the Agent service load it with full rights. Newer Windows versions give the system account a private folder.
- **Security:** a dashboard that is already open stops receiving data within seconds when its account is removed, its password changes or viewing starts to need a sign-in. Until now it went on until the page was closed.
- **Security:** the limit of five wrong passwords in five minutes also holds for guesses sent at the same time.
- **Security:** a computer with its own key can no longer be addressed with the shared key by adding letters to a 15-letter computer name. This affected only the requests for Agent updates.
- **Security:** the Hub keeps the chart history of at most 400 different metrics per computer and day, so an Agent that invents names cannot fill the disk.
- **Security:** passwords are saved with 600,000 PBKDF2 rounds instead of 210,000. A saved password is renewed at the next sign-in, and other browsers signed in to that account then have to sign in once more.
- **Security:** files with keys, codes and passwords are limited to administrators and the service account from the moment they are created. The Agent setup and `Get-ServerPulse.ps1` keep downloads in a folder only administrators can open instead of the temp folder.
- **Security:** `Install-ServerPulse.ps1` refuses to install a new service in a folder that other users can change, and warns when an existing service is in one. The setup wizards always use Program Files.
- Fix: a report with an empty sensor entry was answered with a server error instead of being refused.
- Update the Hub and every Agent. Updating from the dashboard is enough, unless your Hub service runs as LocalSystem (the wizard uses NetworkService): then run the Hub setup once, so that the Hub gets a private folder to unpack into.

## [3.7.1]

- Fix: the "Update available" badge on a computer card stayed in English when the dashboard was in Japanese.
- Fix: the Agent service stopped (Windows started it again) when an AMD graphics driver restarted while the Agent was reading the card. It now asks the driver for a copy of the readings instead of using memory that disappears with the driver, and connects again afterwards.
- Update the Hub, and the Agents on computers with an AMD graphics card.

## [3.7.0]

- New alert for occasional connection drops: at least 3 % of the new connections in the last 30 minutes failed or were slow, even when they are far apart. Until now an alert needed 3 failures in 10 attempts, so a line that lost every twentieth connection for an hour raised none.
- The alert compares the drops with the pings and says whether the local network, the internet line, one target or only new connections are affected. The last means that the router or the provider may be short of sessions or ports.
- The overview shows how many connections failed or were slow in the last 30 minutes for each target.
- Only the Hub needs updating.

## [3.6.0]

- **Security:** releases are signed, with a key that is not on GitHub. The Hub, every Agent and the Hub updater each check the signature, version, component and SHA-256 before anything is installed, so a compromised Hub or GitHub account can no longer put its own program on your computers through an update. A release with a missing or wrong signature is refused, and Manage says why. Versions up to 3.5.0 do not check this, so the step to this version is made the old way: **install the Hub with its setup first, then update the Agents.**
- New: turn off updates from the Hub on a computer with a checkbox in the Agent setup (`Agent:AllowRemoteUpdates`). The Hub cannot turn them back on.
- Manage says when an Agent refused an update, when a queued computer does not ask for it, and, as intended before but never shown, when an update did not finish.
- Fix: an unreadable answer from the Hub to an Agent's update request stopped the Agent service. It is refused and logged now.
- `Get-ServerPulse.ps1` checks the signature too and refuses unsigned releases, including 3.5.0 and older.
- **Security:** the Hub setup no longer writes the install code, which contains the API key, to `C:\ProgramData\ServerPulse\setup-Hub.log`. Until now every Windows user of the Hub computer could read it there. The setup removes codes and keys from older logs and limits the folder to administrators. If other people use the Hub computer, [change the shared key](https://github.com/sleepisfun17/ServerPulse#change-the-shared-key); every Agent then needs the new install code.
- **Security:** `Get-ServerPulse.ps1` no longer prints the key it generates, and the Agent setup no longer puts the install code on a command line. Both scripts accept `-InstallCodeFile`.
- **Security:** updates are prepared in a new folder that only SYSTEM and Administrators can open. The Agent used a fixed folder in the temp folder, and the Hub updater one that the Hub account can write to, so another account could have slipped files into an update. Only the program itself is installed now, and the Agent removes the copy of its settings, with the API key, that earlier updates left in the temp folder.
- **Security:** a new Hub shows its dashboard only after a sign-in. Existing Hubs keep their choice; while viewing is open to the whole network, Manage shows administrators a notice with a button to change it.
- `Install-ServerPulse.ps1 -Component Hub -CheckOnly` works with a Hub that requires a sign-in.
- **Run the Hub setup once for this version** instead of updating the Hub from the dashboard: only the setup replaces the old updater. Manage > Updates reminds you.
- An update also counts as failed when Windows keeps restarting the new version after crashes; the previous version is put back.

## [3.5.0]

- New connection check: the Hub opens a brand-new TCP connection to 1.1.1.1:443 and 8.8.8.8:443 every 15 seconds and closes it right away. It finds drops where new connections fail while pings and existing connections keep working, for example a full NAT session table.
- The overview shows connect time, failures and their reason next to the pings, and the history is kept like that of the pings. Edit the targets under Manage > Network checks.
- New alert when 3 of the last 10 attempts to a target fail, cleared after 10 successes in a row. It says what the drop looks like: the local network, the internet line, new connections only, one target, or the Hub computer itself running out of ports.
- Only the Hub needs updating.

## [3.4.0]

- Active alerts are in a box above the computers, with the current reading, the limit and how long each has lasted. The box is gone when nothing is wrong.
- Alerts survive a Hub restart: they keep their start time and are not notified a second time. The last 100 finished alerts are kept as a history with start and duration.
- Administrators can mute an alert for 1 day, 7 days or until it clears. A muted alert sends no notifications. When a timed mute ends and the problem is still there, it is reported again.
- Manage has "Alert me when this computer goes offline" for each computer, on by default. Turn it off for a PC that is switched off on purpose; its card still shows Offline.
- Changed: the offline alert now comes after 2 minutes instead of 15 seconds, so a restart is less likely to raise one. The card still shows Offline after 15 seconds. Set `Hub:Alerts:OfflineAlertAfterSeconds` to change it.
- A network check that stops answering is now an alert on the dashboard, with the same history and muting.
- Discord messages show the computer's display name.
- Only the Hub needs updating.

## [3.3.1]

- Fix: the SSD wear alert of 3.2.0 could not fire for NVMe drives, because Windows leaves their wear empty. The Agent now reads wear and power-on hours from the drive itself. Update the Agents to get this.
- Fix: the Network chart could open on a hidden, unused adapter. It now opens on the physical adapter with the most traffic, and choosing a drive or GPU no longer stores an adapter nobody picked. An adapter you chose before has to be chosen once more.
- Fix: network totals counted Tailscale and other VPN traffic twice.
- Fix: the computer page colored CPU, memory and drive usage by the Hub's default levels instead of the computer's own.
- The same colors everywhere: amber is close to the alert level, red is above it.
- Memory and volume sizes are counted the way Windows does, so a volume and its drive show the same size.
- The Alerts panel shows a computer's display name.

## [3.3.0]

- Manage > Computers has an "Add a computer" section for administrators: download the Agent setup from the Hub and copy the install code, instead of looking for `data\install-code.txt` on the Hub computer. The Hub checks the setup against the release's SHA-256 before it hands it out.

## [3.2.1]

- Fix: a drive that does not report whether it is an HDD or SSD (common for external drives) used the SSD temperature limit of 70 °C. It now uses the HDD limit of 55 °C unless it is NVMe. Only the Hub needs updating.

## [3.2.0]

- New alerts: a drive reporting Warning or Unhealthy, a drive that has used 90% of its write life, and high temperatures (HDD above 55 °C or SSD above 70 °C for 10 minutes, CPU or GPU above 90 °C for 5 minutes). Only the Hub needs updating.
- Manage has per-computer CPU, GPU and drive temperature limits, and temperatures are highlighted at the same limits.

## [3.1.6]

- Fix: GPU history, charts and the chosen adapter were lost at every restart, because Windows gives a graphics adapter a new ID each boot. The Agent now identifies it by its vendor and device. Update the Agents to get this; GPU history recorded under the old IDs is not carried over.
- Fix: a storage tile or network check lost keyboard focus at every live update.
- Changing a password now signs out that account's other sessions. Everyone has to sign in once again after this update.
- Japanese: the rest of the dashboard is translated, including charts, panels, Manage and the Hub's error messages. Tests now fail on untranslated page text.
- The GPU memory line is teal, so it no longer looks like the temperature line.
- "Last checked" under Manage > Updates follows the chosen language and time format.

## [3.1.5]

- Finished Japanese translation wiring across `ping.js` (network checks), `operations.js` (alerts, recoveries, hourly peaks), and `access.js` (sign-in dialog, header buttons, pending approval badge, Manage tab labels).
- Added optional `code` field to Hub API `ErrorMessage` responses (starting with `tooManyAttempts`) with client-side translation and fallback in `access.js`.

## [3.1.4]

- Fix: header buttons were spread across the top bar after introducing the Display menu; `#display-menu` now aligns the button group on the right again.
- Release workflow now publishes GitHub Releases directly instead of creating a draft.

## [3.1.3]

- Japanese translation support for the dashboard (`i18n.js` with `en` / `ja` dictionaries, key parity test). Added a **Display** popover menu in the header combining Language (Auto / English / 日本語) and Time format (Auto / 12 h / 24 h).
- Chart readability: made the main CPU/GPU temperature line solid instead of dashed, replaced dashed long-range peak lines with thin translucent solid lines, updated CPU/Temp/GPU colors for higher contrast in both dark and light themes, and fixed tooltip color swatches to match the solid line color.

## [3.1.2]

- Overview cards: the CPU and GPU temperatures are now a labeled chip ("49 °C", amber when hot) in a fixed column, so bars and percentages line up on every row and the temperature matches the text beside it.

## [3.1.1]

- New time format button in the header: browser default, 12-hour or 24-hour. It applies to chart axes and tooltips, "Last seen", alerts and ping checks, and is remembered per browser.
- Header buttons sit closer together (one small gap, less padding).
- Fix: overview card bars lined up wrongly when only some rows had a temperature; the temperature column is now always reserved.
- Fix: the CPU and GPU charts sat a few pixels apart. The CPU card now has a Usage / Temp legend row like the GPU card, and chart card headers share one height.

## [3.1.0]

- Dashboard detail layout redesign:
  - Fixed scrollbar gutter to prevent page width shifts when panels open or close.
  - Summary strip now shows a fixed set of 5 tiles (CPU, GPU, Memory, Network, Drives) with `—` when unavailable, removing Hottest, Fullest, Busiest, and Battery from the strip.
  - Temperatures now live with their part: dashed `°C` overlay on the CPU and GPU charts (with GPU temperature in the GPU legend and CPU temperature in the CPU header). Removed the standalone Temperature chart and Temperatures table; remaining sensors appear in an Other sensors panel when present.
  - Replaced the Drives and S.M.A.R.T. tables and standalone Disk I/O card with a single compact Storage panel using balanced tile rows for volumes (with `used / total GB` and R/W speed) and physical drives (model, type, size, hours, health, temperature). Clicking a volume toggles its inline Disk I/O chart; clicking a drive toggles full S.M.A.R.T. details.
  - Overview cards drop the unlabeled Temp bar, show CPU and GPU temperatures beside their own bars, and label the disk row with the fullest drive letter.

## [3.0.6]

- Fix: the setup wizards cut the first letters off the step text ("tarting ...") and the progress bar could stall on non-English Windows. The progress file is now plain ASCII, and the wizard strips a byte order mark before any code page touches it.
- Includes everything in 3.0.5, which was never published: the Agent and Hub update scripts wait for the service process to exit, retry file copies, restart the service even if restoring fails, and write update.log as UTF-8.

## [3.0.5]

- Fix: an Agent update could fail with "the file ServerPulse.Agent.exe is in use" and leave the service stopped. Windows reports a service as stopped a moment before its process lets go of the exe. The update script (Agent and Hub) now waits for the process to exit, retries the file copies, writes update.log as UTF-8 (a localized Windows error message was unreadable) and always starts the service again, even when restoring the old files fails. The Updates tab also says when a sent update never finished.

## [3.0.4]

- Themed controls everywhere. Dropdowns are now a themed button with a themed, keyboard-accessible option list (arrow keys, Home/End, type-ahead, Escape) instead of the browser's own popup; checkboxes, number and search fields, scrollbars, text selection, expand/collapse markers and dialogs (soft blur, short entrance, a pressed state on buttons) follow the light and dark theme too. All motion is off under "reduce motion".

## [3.0.3]

- Fix: Agents could not be updated from the dashboard once the Hub already ran the newest release. The Update buttons and "Update all computers" now depend on each Agent's own reported version (an Agent that has not reported yet is tried anyway), computers already on the newest release are skipped, and an Agent that is up to date drops out of the queue.

## [3.0.2]

- Update the Hub from the dashboard. Manage > Updates has **Update the Hub to <version>**: the Hub downloads its package, checks the SHA-256 from SHA256SUMS.txt and leaves a request for a new SYSTEM scheduled task ("ServerPulse Hub Updater", registered by the Hub setup, removed by its uninstaller) which re-checks it, swaps ServerPulse.Hub.exe, restarts the service and restores the old file if the new one does not stay running. Run the Hub setup of this version once to install the updater; later updates need no wizard.
- The Updates tab shows each Agent's state: up to date, queued, installing or ready to update.

## [3.0.1]

- The ServerPulse logo and name in the header link back to the overview.
- Dropdowns (disk, network, GPU and sensor pickers, Manage) look the same in both themes, with a chevron and a themed option list instead of the system control.
- Detail page layout: Temperatures is a full-width table (sensor, type, temperature) instead of a tall card, the small panels below it share one height, and a unit such as "°C" never wraps onto its own line.

## [3.0.0]

**Update the Hub first.** Agents of this version send schema version 4, which a 2.x Hub rejects. A 2.x Agent keeps working against this Hub.

- New dashboard layout. The overview shows one card per computer (grouped, in your order): bars for CPU, RAM, fullest disk and GPU that turn amber near, and red above, that computer's own alert level; network speed, hottest temperature, uptime, battery and Agent version when there is data; an "Update available" badge for Agents older than the Hub or the newest release. A filter box (Ctrl+K), a list layout and, for administrators, a bell that opens the computer's alert levels. Clicking a card opens that computer on its own page (#/node/<name>; the browser Back button returns to the overview); charts sit in a two-column grid with full-width Drives and S.M.A.R.T. tables below. Empty panels are hidden.
- More metrics (Agent schema 3 and 4, all optional): GPU usage, memory and engines of any brand, with a GPU chart; physical drives with type, interface (NVMe, SATA, USB), firmware, health, temperature, wear, hours powered on, start/stop cycles and errors (temperature, wear and hours need the Agent to run as LocalSystem or an administrator); page file use, processor queue length and CPU model; Agent version, IP addresses, boot time and laptop battery. New temperature chart and a Temperatures panel; thermal zones stay opt-in. ServerPulse.Agent.exe --probe prints what an Agent can read without a Hub. New Agent settings EnableGpuMetrics and EnablePhysicalDiskMetrics (both on).
- CPU and GPU temperature. The Agent now uses LibreHardwareMonitor (new dependency, Agent:EnableHardwareSensors, on by default): GPU temperature, power, fan and clock for AMD, NVIDIA and Intel cards need no driver; the CPU package and hottest-core temperatures need the PawnIO driver and an Agent running as LocalSystem or elevated. The Agent wizard has an unchecked "Install the PawnIO driver" page (the official setup from namazso/PawnIO.Setup 2.2.0, verified against a pinned SHA-256 and its signature; `Install-ServerPulse.ps1 -InstallPawnIO`). Cards get a Temp bar, the summary strip a hottest reading, and the detail page a Temperature chart with history (new optional `system.sensors`).
- Charts: an Average / Max picker on the 24 h, 7 d and 30 d ranges, memory in percent or GB, a light fill under each line and one tooltip with every line at that time.
- Updates from the Hub. The Hub checks GitHub once a day for a newer published release (Hub:Updates). Manage > Updates (and the Update button on each computer) queues an Agent update: the Agent downloads the package from the Hub, checks its SHA-256 against the release's SHA256SUMS.txt, swaps its files, restarts, and puts the old files back if the new version does not stay running. The Hub itself is still updated with its setup wizard. The release workflow now attaches SHA256SUMS.txt; older releases cannot be installed from the Hub.
- Alerts: alert levels (CPU, memory, drive) can be set per computer under Manage > Computers.
- Network checks. Administrators add targets (router, NAS, 1.1.1.1) under Manage > Network checks; the Hub sends three pings every 30 seconds, shows latency and loss with a chart and keeps history. Only your own network, Tailscale and a few public resolvers are allowed (Hub:Ping:AllowAnyAddress lifts that). A target that fails three checks in a row raises one alert to the Discord / Event Log notifier.
- Manage is now tabbed (Computers, Network checks, Accounts, Updates, Settings) with themed confirmation dialogs instead of browser pop-ups. Computers can be put in groups and reordered.
- Setup wizards: a progress page with step text while installing; a Hub HTTPS port field and an optional Windows Firewall rule for Tailscale (100.64.0.0/10); a Start Menu shortcut and an optional desktop shortcut to the dashboard; a ServerPulse icon for the programs, wizards and browser tab; the install code file is now writable by the Hub service so changing the address or port refreshes it.
- Fix: the wizards' "is the Hub answering" check failed on Windows PowerShell 5.1 whenever the Hub already listed two or more computers, so a correct install looked like a failure and was rolled back.
- The network chart no longer defaults to a virtual adapter (Hyper-V switch, VPN, VMware).
- Hub and Agent: new settings Hub:Updates (Enabled, Repository, CheckHours), Hub:Ping (Enabled, IntervalSeconds, AllowAnyAddress). New endpoints GET /api/version, GET /api/ping, GET /api/ping/{id}/history, GET /api/agent/update, GET /api/agent/update/package and, for administrators, POST /api/admin/updates/check, POST /api/admin/machines/{name}/update, PUT /api/admin/machines/{name}/alerts, PUT /api/admin/machines/order, POST /api/admin/ping, DELETE /api/admin/ping/{id}.

## [2.3.0]

- Chart history. The Hub keeps one-minute averages and peaks for 7 days and ten-minute averages and peaks for 30 days in data\serverpulse.db (SQLite), so it survives restarts. A range picker (1 h, 24 h, 7 d, 30 d) on the computer's detail view redraws the CPU, memory, disk and network charts from it, with the peak of each period as a dashed line. The one-hour view stays live. New GET /api/nodes/{hostname}/history?range=24h|7d|30d&keys=... and settings Hub:History:MinuteDays, TenMinuteDays and Enabled. If the database cannot be opened the Hub keeps running and shows 'History is not available'.
- The dashboard remembers your choices in the browser after a refresh: the selected computer, time range, drive, network adapter and VM pickers, the open tab and the Hourly Peaks sort.
- Manage shows the size of the history database.
- New Hub dependency: Microsoft.Data.Sqlite.

## [2.2.0]

- Dashboard sign-in. The first visit creates the administrator with a one-time setup code (data\setup-code.txt); administrators can add read-only viewer accounts and choose whether viewing needs a sign-in (open to the LAN by default). Passwords are salted PBKDF2 hashes, sign-in is rate-limited, and a removed account stops working at once. ServerPulse.Hub.exe reset-admin recovers a lost administrator password.
- Add computers from the dashboard. An Agent with a valid key that the Hub does not know waits under Manage → Waiting for approval; approve it (with an optional display name), rename it or remove it with no file editing or restart. Machines are stored in data\machines.json; Hub:Nodes is still merged in. The shipped Hub:Nodes is now empty.
- The dashboard shows the full computer name. Agents send it as the optional ullName (schema version 2); the Hub still matches on the 15 characters Windows reports.
- Wizards check the install code (Agent) or the Hub address before installing, stay open when the install fails so the settings can be corrected (Back, then Install again), offer **Change** when updating, and show one plain sentence instead of PowerShell error details. The Agent installer treats "waiting for approval" as success. The Hub wizard no longer asks for computer names and can show the setup code and open the dashboard.
- New Hub:DataPath setting (default data).

## [2.1.3]

- Computer names longer than 15 characters now work in Hub:Nodes and Hub:NodeKeys: Windows reports only the first 15 characters, so the Hub shortens configured names the same way (two names that collide are rejected at startup). The Agent's roster error explains the rule.

## [2.1.2]

- The Hub wizard asks for the address Agents use to reach the Hub (`-HubHost` / `Hub:Tls:Host`), so the install code works when the computer name does not resolve on the network (for example a name ending in a hyphen).

## [2.1.1]

- Fix: the Hub wizard's "Show the Agent install code" option failed with "no permission" because it opened the protected file as a non-elevated user.

## [2.1.0]

- New `Get-ServerPulse.ps1` release asset: one-command install, update check and manual update from GitHub releases, with SHA-256 verification.
- The Hub creates its own HTTPS certificate on first start (`Hub:Tls:SelfSigned`, default on in the shipped settings) and listens on port 7043; Agents pin its SHA-256 fingerprint with `Agent:HubCertificateSha256`, so no certificate authority or `Kestrel` section is needed. Existing installs keep their settings and listeners. The installer opens the port to the local subnet and prints the fingerprint.

- The Hub writes an Agent install code (`data\install-code.txt`) holding its address, key and certificate fingerprint. `Install-ServerPulse.ps1 -InstallCode` and `Get-ServerPulse.ps1 -InstallCode` configure an Agent from it. The installer also gained `-ServiceAccount` (built-in accounts need no password) and, for the Hub, `-HubApiKey` and `-Nodes`.
- New Inno Setup wizards (`ServerPulse-Hub-Setup-<version>.exe`, `ServerPulse-Agent-Setup-<version>.exe`) are built by the release workflow and attached to each release.

## [2.0.1]
- Dashboard highlights and the Hourly Peaks "Above CPU threshold" column follow `Hub:Alerts`. The hourly API fields are now `cpuThresholdPercent` and `cpuAboveThresholdSeconds` (were `cpuAbove85Seconds`); saved history from earlier builds still loads.
- Test package updates only; no other runtime changes.

## [2.0.0]

- Agent schema version 2 adds thermal readings, collector diagnostics and Hyper-V VM ids. The Hub still accepts version 1 Agents.
- Alert thresholds are configurable under `Hub:Alerts`, memory alerts were added, and stale alerts clear when a drive or service disappears.
- The Hub can post alert and recovery transitions to a Discord webhook.
- Nodes can have their own API key under `Hub:NodeKeys`; a node with a key accepts only that key. Existing shared-key setups keep working.
- The Hub refuses to start with an API key shorter than 16 characters.
- The dashboard has a light theme that follows the system setting, with a toggle in the header.
- Unit and endpoint tests run in CI. Package versions are locked with `packages.lock.json`.
