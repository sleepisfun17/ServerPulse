# Changelog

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
