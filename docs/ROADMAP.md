# Roadmap

Start here when picking up work.

## Waiting for a person

- **3.9.1, dashboard UI/UX fixes:** built and tested (`dotnet test` 388/388); waiting for a real-browser check (dark/light, phone/desktop, English/Japanese: masthead nav, phone Display popover, Manage alert-levels grid and Save confirmation without background refresh clobbering edits, Overview checks range picker, themed Chart.js tooltips, smooth `<details>` and dialog close, backdrop click-to-close).
- **3.9.0, power use and costs: released 2027-01-02.** The published files match the manifest and its signature matches the main key. Installed on real computers. Processor power comes from the Windows energy meter, graphics power from the card, the rest is an estimate per computer; prices are shared or per computer. Tested in consoles with a real Agent against the new Hub and the released 3.8.0 Hub (the Agent falls back to schema 4), and with made-up energy in headless Edge (dark, light, phone, Japanese). Real readings were seen with an Intel processor and an AMD card. Open: which other processors have an energy meter, and how close the numbers are to a meter at the wall ([checklist](TEST-CHECKLIST.md#2-new-in-390)). Not planned yet: prices by time of day, basic fees, and smart plugs for the real total.
- **Next, 3.10.0:** turn single alert types off per computer, alerts off per ping or connection target, and the alert for occasional drops off in Manage.
- **Planned next, Wake-on-LAN (with and without Agents):** replace a separate WoL tool (such as UpSnap) in the same LAN control center.
  - **Monitored computers (with Agent):** optional `wol` settings (`mac`, optional `broadcast`, optional `port`, default 9) stored per computer in `data/machines.json` and editable under **Manage > Computers**. Schema 6 (optional): Agent reports physical wired Ethernet MAC address(es) in `system`; the Hub auto-fills the MAC on first report without overwriting a manually entered value. When an Agent computer is `OFFLINE` and has a MAC, signed-in administrators see a **Wake** button on the overview card and detail header (shows **Waking…** until it comes online or times out).
  - **Agentless devices (no Agent — e.g. a household PC, NAS, or Linux box):** stored in `data/wol.json` and managed under **Manage > Wake-on-LAN** (name, MAC address, optional IP/hostname for live On/Off ping status, optional broadcast address/port). Shown in a compact **Wake-on-LAN** panel on the overview with On/Off status and an admin-only **Wake** button. Kept separate from Network checks so devices that are normally turned off never trigger downtime alerts or red outage counts; after clicking **Wake**, ping polling temporarily speeds up (~60 s) so the status flips to **On** promptly.
  - **Packet delivery & security:** admin-only endpoints (`POST /api/admin/machines/{name}/wake`, `POST /api/admin/wol/{id}/wake`), CSRF header required, rate-limited. Sends the standard 102-byte UDP magic packet (`6×0xFF` + `16×MAC`) to the configured broadcast address or the subnet broadcast of each active physical IPv4 interface on the Hub (skipping loopback/virtual/VPN NICs, fallback `255.255.255.255`) so multi-NIC Windows Hubs reach the real LAN. Broadcast and ping addresses follow the same private-LAN rules as `PingPolicy`. Out of scope for now: remote shutdown/reboot (keeps Hub→machine blast radius minimal) and scheduled wakes.
- **3.8.0, alert history and pauses: released 2026-12-30.** The published files match the manifest and its signature matches the main key. The released Hub was tested in a console with made-up alerts in headless Edge (dark, light, phone, Japanese). A pause during a real router restart is not confirmed yet: work through [the checklist](TEST-CHECKLIST.md#3-still-open-from-earlier-releases).
- **3.7.2, fixes from a security review: released 2026-12-29.** The published files match the manifest and its signature is valid. The real updates are not confirmed yet ([checklist](TEST-CHECKLIST.md#3-still-open-from-earlier-releases)).
- **3.7.1, AMD driver restart:** built and tested, but not yet seen surviving a real restart. On a PC with an AMD card press Win+Ctrl+Shift+B: the Agent service keeps running and the GPU readings return.
- **3.7.0, alert for occasional drops: released 2026-12-25.** The published files match the manifest and its signature matches the main key. The Hub and the Agents were updated from 3.6.0 with the dashboard buttons, the first real update with the signature checks; the alert history and charts were kept. The alert was built after a real case in which about 4 % of new connections failed and 5 % were slow while no ping was lost, and no alert appeared. Tested with fakes that repeat its spacing; not yet seen on a real line. Check that it appears during the next drops and stays silent on a normal day; the limits are settings.
- **3.6.0, security fixes: released 2026-12-25**, the first signed release. Built: secrets out of setup output and logs, protected update folders, sign-in by default, signed releases, and `Agent:AllowRemoteUpdates`. The published files match the manifest and its signature matches the main key. The Hub and all Agents were updated from 3.5.0 on real computers. **Next:** turn off updates from the Hub on one computer and finish [the checklist](TEST-CHECKLIST.md#3-still-open-from-earlier-releases).
- Tested in Windows Sandbox on 2026-12-25: a planted link in place of the log folder, the 3.5.0 Hub setup followed by the new one, an Agent update from 3.5.0, a broken build that exits immediately for both Agent and Hub (the old version came back), a good update for both, and the Agent wizard. Also there, with throwaway keys and a fake GitHub: 3.5.0 Agent to the first signed version, a signed update of Agent and Hub, unsigned, foreign-key, re-labelled and changed releases (all refused), a new Agent with a 3.5.0 Hub, a Hub that sends another package than the signed one, and updates turned off in the wizard. Not yet seen: a refused release on a real computer (accepting a good one was seen with 3.7.0), a new version that crashes only after it started, a wrong install code in the new wizard, and other Windows versions ([checklist](TEST-CHECKLIST.md#3-still-open-from-earlier-releases)).
- **3.5.0, new connection check:** install it on the Hub and compare it with another monitor during the next real drop: do the failures match, and is the likely cause right? A real drop was seen (new connections failed, pings did not; the cause is not proven). Not yet seen: real port exhaustion (10048, 10055). The check covers the Hub computer only; running it in the Agent (new schema version) would also show port exhaustion on other PCs.
- Tested on real computers on 2026-12-19: the Hub updated itself 3.0.2 -> 3.0.3 through the SYSTEM updater task, and the Agents updated from the dashboard afterwards. Not yet seen: the NVIDIA GPU sensors.
- Open the dashboard in light and dark at phone and desktop width. Check node card selection, badges, chart colors, the header buttons and the Manage panel.
- Look at the 24 h and 7 d charts (CPU, GPU, Memory, Network, volume I/O) on a machine with a day or more of history: the dashed CPU and GPU temperature lines on the °C axis, the day labels on the 7 d axis, and the 12/24-hour setting on both. Only the 1 h range was checked in a browser (3.1.1).
- Give one Agent its own `Hub:NodeKeys` key and confirm it reports while the shared key is rejected for that node.
- Run the Agent with each role enabled (Hyper-V, SQL, file server, thermal) on the matching machine.
- (Optional) Send a real alert to a Discord webhook and a recovery message.

## Goal: a Windows replacement for Beszel

Decided 2026-12-18: Windows only (use Beszel for any Linux box), LAN only (no internet exposure), administrators plus read-only viewers, updates applied manually (one click, never automatic). Discord stays but is hidden (docs in [notifications.md](notifications.md)) until the notifications release. Each release below ships on its own; old Agents keep working against a newer Hub, and new metrics are optional fields behind a schema version.

### Done

- **2.1: setup without certificate work.** Self-signed Hub certificate with Agent fingerprint pinning, one install code, Inno Setup wizards, firewall rule. Unsigned, so SmartScreen warns.
- **2.2: sign-in and machines in the UI.** First visit creates the administrator with a one-time setup code; viewer accounts; open or sign-in-required viewing; approve, rename and remove computers from the dashboard; full computer names; wizards check settings before installing and stay open on failure.

### Planned, in this order

History comes first because every new chart is only worth an hour without it, and it brings the database the later releases build on.

#### 3.0 layout and design fixes: built 2026-12-19, waiting for a real-browser check

All five steps below are built. Checked with Edge over its DevTools protocol (true 390 px phone emulation, 1440 px desktop, dark and light, Manage signed in): no sideways overflow, no console errors. The earlier phone overflow and blank wide layout were headless-Edge artifacts (a desktop window cannot be narrower than about 500 px), not page bugs. Temperatures still show only drive readings when the Agent runs as LocalSystem; CPU and GPU temperatures wait for the LibreHardwareMonitor and PawnIO work.

Found on 2026-12-19 from headless Edge screenshots at 390, 800, 1100 and 1440 px of a console Hub fed by a real Agent, plus a screenshot of Manage. Steps 1 and 2 are bugs and go straight in; steps 3-5 change the look, so 2 rendered previews (dark and light, real data) come first, as the playbook's anti-AI-slop process asks.

1. **Bugs (no preview needed).**
   - Phone (390 px): node cards, chart headers, the Alerts row and the Network dropdown run off the right edge; header buttons wrap to two lines. Find the overflowing tracks (`minmax(0, 1fr)`, `min-width: 0`, select widths) and shorten the header on phones.
   - Wide layout (1100 px and up) rendered only "Server overview" in headless Edge, while it works in a normal browser. Confirm whether a chart resize loop is involved before calling it a headless quirk.
   - Right-hand panels had no spacing between them (fixed: `#hardware-panels` is now a grid with a gap).
   - Network chart defaulted to the Hyper-V "vSwitch (Default Switch)" (fixed: vSwitch and Default Switch sort last).
   - Manage alert boxes use the placeholder as the label, so a filled box no longer says what it is, and the Hub default is not shown. Use real labels and show "85 (default)".
   - Manage update line contradicts itself ("No published release found" plus "latest release has no Agent package"). Since signed releases, one sentence says why the newest release is refused.
2. **Temperatures are collected but not visible enough.**
   - Today: drive temperatures need the Agent running as LocalSystem (the default) and appear only in the Temperatures side panel; thermal zones are off by default (`EnableThermalMetrics`); GPU temperature has no source yet; CPU temperature needs LibreHardwareMonitor with PawnIO (not built). History already records `temp:gpu:*` and `temp:disk:*`, but no chart shows them.
   - Add the hottest current temperature to the node card (only when a reading exists), a Temperature chart with the range picker, and a plain note in the panel when no source is available ("Run as LocalSystem for drive temperatures; CPU temperature needs PawnIO").
3. **One screen, less scrolling (preview first).**
   - Put the important numbers above the fold: card row, then a compact summary strip (CPU, memory, GPU, hottest temperature, busiest drive), then charts.
   - Charts in an even grid; an odd last chart spans the full width instead of leaving half a row empty.
   - Drives become one compact table (drive, usage bar with %, free of total, read/write); physical drives collapse into one line ("5 drives healthy") that expands, and only a drive that is not Healthy is shown open.
   - Side panels (Drives, Graphics, Temperatures, System, Windows services) move into a balanced grid under the charts on narrow screens and a scrollable column beside them on wide screens, each with consistent spacing and headings; empty panels are hidden instead of saying "No services configured".
4. **Manage dialog (preview first).** Tabs: Computers, Accounts, Updates, Settings. Computer rows: name, display name, Save, Remove, Update, and an "Alert levels" expander with labelled fields. Accounts rows match the computer rows. Updates tab holds the version status and "Check now" / "Update all".
5. **Check.** Screenshots at phone and desktop width in dark and light after the change, plus one pass in a real browser.

#### 3.1 Beszel-style layout and features (planned 2026-12-19)

Compared against the overview and detail pages of Beszel. Build in this order; each phase ships on its own and keeps old Agents working (new Agent fields stay optional, gated on a schema version).

1. **Overview and detail as separate views (built 2026-12-19; Agent IP and version in the header wait for phase 4).**
   - Overview page: machine cards only, grouped by Group, in the saved order. Clicking a card opens a detail view at its own address (`#/node/<name>`), with Back and browser back both returning to the overview, and the overview scroll position kept.
   - Detail view uses the full width: charts in a 2-column grid, then full-width tables (Drives, Physical drives / S.M.A.R.T., Services, role panels) below instead of the narrow sidebar.
   - Detail header on one line: status, IP address, uptime, OS, CPU model, total RAM, Agent version. Only facts the Agent reports; nothing invented.
2. **Compact cards with colored bars (built 2026-12-19, except Agent version, which waits for phase 4).**
   - Each card: CPU, Memory, fullest Disk, GPU (when present) as horizontal bars colored by level (normal / near / over the machine's own alert level, using tokens), plus Net throughput, hottest temperature, uptime and Agent version.
   - Show a row only when it has data (no empty Battery or Services rows, unlike Beszel).
   - An optional list (table) layout toggle for many machines, remembered per browser.
   - Filter box on the overview (name, display name, group), with Ctrl+K to focus it; keyboard shortcuts ignore typing in inputs.
   - Bell button on each card (administrators only) opens that machine's alert levels directly.
3. **Chart polish (built 2026-12-19; the long-range lines were only checked against two minutes of history, so look at a real 24 h and 7 d chart).**
   - Average / Max toggle on 24 h, 7 d and 30 d (history already stores both).
   - Memory chart can show GB as well as %; light area fill under lines; consistent hover tooltips across charts.
4. **Agent system facts (schema 4, optional fields): built 2026-12-19.** The Agent sends one optional `system` object (version, addresses, boot time, battery). The battery reading and the Update badge were not seen on a real laptop or an outdated Agent: the development PC has no battery and every component was 3.0.0.
   - Primary IPv4 address(es), total RAM, Agent version, boot time; battery percent and charging state on laptops.
   - Hub shows the Agent version per machine and an "update available" badge when it is older than the latest release.
5. **Full S.M.A.R.T. table: built 2026-12-19.** Interface (NVMe/SATA/USB), firmware and start/stop cycles are new. Temperature, hours, wear, errors and cycles come from Windows reliability counters, which need an administrator or LocalSystem, so they have not been seen on real drives yet: run ServerPulse.Agent.exe --probe as administrator to check. Windows does not expose a true power-cycle count; start/stop cycles is the closest counter.
   - Per physical drive: model, interface (NVMe / SATA / USB), capacity, health, temperature, power-on hours, power cycles, wear, read/write errors. Power cycles is new in the Agent; the rest is already collected (temperature and wear need the Agent running as LocalSystem).
6. **Ping monitors (Hub side): built 2026-12-19.** Targets are limited to private LAN ranges, Tailscale (100.64/10), IPv6 unique-local and the resolvers 1.1.1.1, 1.0.0.1, 8.8.8.8, 8.8.4.4, 9.9.9.9 and 149.112.112.112; host names are re-resolved on every check and a name that points elsewhere counts as down. Hub:Ping:AllowAnyAddress lifts that (loopback stays blocked). Three pings every 30 s; an outage alert needs three failed checks in a row and goes to the Discord/Event Log notifier only (it does not appear in the dashboard Alerts list yet). The ping-down alert has never reached a real Discord webhook.
   - Administrators add targets (router, 1.1.1.1, a NAS); the Hub pings each every 30 s and records latency and packet loss in the history database, with a chart and an optional alert when a target is down. LAN/known targets only; no scanning.
7. **Check.** Unit tests for new endpoints and schema 4; DevTools-protocol screenshots (390 px phone, 1440 px desktop, dark and light, overview, detail, Manage); then a pass in a real browser.

#### 2.3 History (about 30 days): built, waiting for a browser check

- One SQLite database, `data/serverpulse.db` (Microsoft.Data.Sqlite; commit the lock files). WAL mode, writes batched every few seconds off the ingest path.
- Storage tiers per machine: 1-minute average and peak for 7 days (this serves the 24 h range), 10-minute average and peak for 30 days (7 d and 30 d ranges). Per-second samples are not stored: the live one-hour ring in memory still gives full detail for the last hour. Retention days are a setting (`Hub:History`). Rollup and pruning run in the background.
- Chart ranges 1 h / 24 h / 7 d / 30 d on every chart; peaks shown as a faint band so a short spike is not averaged away. History survives Hub restarts.
- The live stream sends only the last hour; longer ranges load on demand from a new `GET /api/nodes/{hostname}/history?range=` endpoint. This also fixes the large SSE snapshot (see Open work).
- Not done: importing `data/machines.json` and `data/hourly-peaks.json` into the database. Both keep working as they are (Hourly Peaks still covers 7 days from its JSON file), so the move was left for when something needs it, for example per-machine layouts in 2.5. `users.json` stays a separate, ACL-restricted file.
- Database size estimate and a "storage used" line in Manage.
- **Remember view choices.** The disk, network and VM dropdowns, the selected machine, the open tab, the Hourly Peaks sort and the chart range are saved in the browser (localStorage, per machine) and restored after a refresh. Today they reset on every reload. A choice that no longer exists (a removed drive) falls back to the first item.

#### 2.4 More metrics (Agent schema version 3)

Everything here is read without extra installs unless marked optional. Each collector reports "unavailable" instead of failing the sample, like the role collectors today.

- **GPU, any brand.** Windows GPU counters (`GPU Engine` utilization per engine type: 3D, video encode, video decode, compute, copy; `GPU Adapter Memory` dedicated and shared use), grouped per adapter and named through DXGI. Works for NVIDIA, AMD, Intel and integrated graphics on Windows 10 1709 and later.
- **NVIDIA extras (automatic when the NVIDIA driver is present).** Temperature, power draw and limit, fan, clocks and total memory through NVML (`nvml.dll`, installed with the driver).
- **Physical disks.** Per drive: model, health status, temperature, wear, power-on hours, read and write error totals (Windows storage reliability counters, `MSFT_PhysicalDisk` and `MSFT_StorageReliabilityCounter`). Read every 5 minutes, not every sample. The Agent already runs as Local System, which these need.
- **All drives at once.** Every fixed volume gets its own usage bar and I/O chart, plus latency (`Avg. Disk sec/Transfer`) and queue length. The machine card keeps showing the fullest drive.
- **Memory extras.** Page file use and size (Windows' swap), committed memory, and memory compression where reported.
- **CPU extras.** Processor queue length (the Windows stand-in for load average), per-core usage on demand, and the CPU model name.
- **Network.** Total across adapters, and virtual or unused adapters (such as Wi-Fi Direct `Local Area Connection*`) hidden by default.
- **One Temperatures panel** that merges every source: thermal zones (today), drives, GPU, and the optional CPU add-on below.
- Payload-size check: a sample with many drives and adapters must stay well under the 64 KiB ingest limit; slow-changing data (disk health, model names) is sent every few minutes, not every sample.

#### 2.5 Customize and configure from the Hub

- **Agent settings from the Hub.** The Agent asks the Hub for its settings (`GET /api/agent/config`, key-authenticated) every minute. Administrators set per machine: Windows services to watch (picked from a list the Agent reports), role collectors on or off (auto-detected by default: Hyper-V, SQL Server, file server), optional add-ons, and the sample interval. `appsettings.json` on the Agent becomes the fallback for a Hub that is unreachable or older. This channel is also what updates in 2.7 use.
- **What the dashboard shows.** Per machine, administrators hide drives, adapters, GPUs or whole panels and reorder them; viewers see the same layout. The overview cards can show a chosen metric set (for example CPU, RAM, GPU, hottest temperature).
- **Rest of the old "machines in the UI" phase.** "Add machine" that issues a per-machine key and install code, pause a machine (keep its history, stop alerts), and alert settings moved from `appsettings.json` into the database with a one-time import.

#### 2.6 Alerts and notifications

Decided 2026-12-19: only per-machine alert levels (done) and Discord are in 3.0.0. The other channels (ntfy, Telegram, email, webhook, Send test buttons) and the alert history list are postponed until someone needs them; nothing else depends on them. The alert history, muting, per-computer offline alerts and ping alerts on the dashboard were built in 3.4.0; the other channels are still open.

- Per-machine thresholds, edited in the UI, with defaults: CPU, memory, each drive, GPU use, temperatures (any source), disk health and wear, page file, bandwidth, services, offline.
- Notification channels: Discord (already there), ntfy, Telegram, email (SMTP), and a generic webhook. Each has a "Send test" button and secrets stored like passwords (never logged, never sent back to the browser).
- An alert history list with how long each alert lasted (done in 3.4.0).

#### 2.7 Updates from the Hub

- The Hub checks GitHub releases once a day and shows "Update available" for itself and for each Agent.
- Agents download the new build from the Hub (only the Hub talks to the internet), check its SHA-256 and update through the installer with rollback; one click per machine or "update all". The Hub updates itself the same way, or by running the new wizard.
- `scripts/Get-ServerPulse.ps1` stays for manual installs.
- The repository will be made public before this release (decided 2026-12-18), so the Hub reads releases without a token.

#### 2.8 Windows extras

- Top processes by CPU and memory (top 10, sent every 30 seconds, only while someone views that machine).
- Pending reboot (Windows Update and other reasons), last boot time, last Windows Update install date.
- Counts of errors and warnings in the System and Application event logs over the last hour, with the newest messages on demand.
- **CPU and motherboard temperatures (optional, off by default).** Windows has no supported CPU temperature interface, so the Agent reads sensors through a separately installed, signed driver or another tool, never a driver it ships itself. Picked per machine in the Hub:
  1. **LibreHardwareMonitor with PawnIO (main source).** LibreHardwareMonitor replaced the WinRing0 driver that Microsoft Defender flags with PawnIO, a signed open-source driver (PawnIO 2.1.0 is supported from LibreHardwareMonitor 0.9.6). The Agent uses the `LibreHardwareMonitorLib` package (MPL-2.0; keep its license notice) for CPU package and core temperatures, CPU power and clocks, motherboard sensors and fans. PawnIO must be installed: the Agent wizard gets an optional "Install PawnIO for CPU temperatures" checkbox that runs PawnIO's own signed setup (downloaded from its official release and hash-checked); the Agent only detects it otherwise. The owner already uses PawnIO in another project. Some chipsets lost sensors in the WinRing0 to PawnIO move, so a missing value shows as "unavailable", not zero. Check before building: the current library and PawnIO versions, and that the Local System service reads the sensors.
  2. **HWiNFO shared memory (fallback).** Reads everything HWiNFO shows while it runs with "Shared Memory Support" on. The free HWiNFO switches shared memory off after 12 hours until it is turned on again by hand (HWiNFO Pro has no limit), and HWiNFO usually runs only after sign-in, so it suits HWiNFO Pro owners or short checks, not 24/7 monitoring. The dashboard shows "HWiNFO shared memory is off" instead of silently going blank.
  Values appear in the Temperatures panel from 2.4 and can raise alerts from 2.6.
- Optional later: Docker Desktop containers, battery and UPS status.

### Open decisions

- Layouts are per machine for everyone (planned) or per user (2.5).

Settled 2026-12-18: the repository goes public before 2.7; CPU temperature comes from LibreHardwareMonitor with PawnIO (the wizard may install PawnIO), with HWiNFO shared memory as a fallback because the free version stops sharing after 12 hours; history keeps every sample 24 h, 1-minute average and peak 7 d, 10-minute average and peak 30 d (peaks keep short spikes visible on long ranges).

## Open work

- Setup wizards now show a progress page with step text (built 2026-12-19); still to confirm on a real install that the bar advances and the window stays responsive.

- `NodeStore` lock cost was measured on 2026-12-17 (release build, 20 nodes with a full hour of samples): `Subscribe` holds the lock about 1-2 ms, an ingest about 2 microseconds and `GetNodes` 7 microseconds, so the single lock is not a bottleneck and was left alone. The real cost of an SSE connect is the initial snapshot: about 11.7 MiB of JSON and 50-80 ms CPU per client at 20 nodes (roughly 1.7 MiB and under 10 ms at 3 nodes), serialized outside the lock for each client. 2.3 changes the snapshot; until then, if nodes grow well beyond a handful, cache the serialized history for a second.
- When an administrator opens viewing, read endpoints are unauthenticated by design (LAN only); `/api/stream` allows 32 clients with no per-address limit. Viewers cannot change their own password; an administrator sets it.
- Plain `http://` on the Hub port gets no answer (the port speaks only HTTPS); a redirect needs protocol sniffing on the listener.
- P/Invoke uses `DllImport` and raw `IntPtr` counter handles; migrate to `LibraryImport` only if AOT or trimming becomes a goal.

## Known limits

- Windows-only; Agents and the Hub are unsigned self-contained win-x64 executables.
- The one-hour live detail is kept in memory and is lost on Hub restart; the 24 h, 7 d and 30 d ranges come from the database and survive it, but only for metrics recorded since 2.3 (CPU, memory, per-drive I/O, per-adapter network). Hourly summaries (seven days) still come from `hourly-peaks.json`.
