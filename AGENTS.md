# AGENTS.md

Authoritative guide for coding agents working in this repository. [CLAUDE.md](CLAUDE.md) is the short entry point; open work is in [docs/ROADMAP.md](docs/ROADMAP.md) and feature status in [docs/README.md](docs/README.md).

## Overview

ServerPulse monitors Windows machines on a LAN. An **Agent** (Windows service, one per monitored machine) pushes a JSON metrics sample to a central **Hub** (ASP.NET Core minimal API + Windows service) every few seconds. The Hub keeps one hour of detailed samples in memory, persists seven days of hourly summaries to disk, raises alerts, and serves a single-page dashboard. Windows-only, .NET 10 (`global.json` pins SDK 10.0.100, rollForward latestFeature).

## Commands

```powershell
dotnet build ServerPulse.slnx
.\Publish.ps1                                   # self-contained single-file win-x64 → artifacts\publish\{Agent,Hub}
.\Publish.ps1 -OutputDirectory <dir>
```

```powershell
dotnet test ServerPulse.slnx                    # xUnit, tests\ServerPulse.Tests; CI runs the same on windows-latest
```

To exercise changes end to end, run both components in consoles:

```powershell
$env:Hub__ApiKey = 'dev-key-0123456789'; $env:Hub__Tls__SelfSigned = 'false'; dotnet run --project src/ServerPulse.Hub   # http://127.0.0.1:5080; without the override it listens on https://0.0.0.0:7043 with a self-signed certificate
```
```powershell
$env:Agent__ApiKey = 'dev-key-0123456789'; $env:Agent__HubUrl = 'http://127.0.0.1:5080'; dotnet run --project src/ServerPulse.Agent
```

The Hub refuses to start without `Hub:ApiKey`. Computers live in `MachineRegistry` (`data/machines.json`, merged with `Hub:Nodes` at start); an unknown host with a valid key is recorded as pending (cap 50) and the Agent sees the same 403 as before, except `/api/agent/check` answers 202 when the request says `allowPending`. The Agent's computer name is at most 15 characters, so the optional `fullName` (schema 2) carries the DNS name. `ServerPulse.Agent.exe --check` (optionally `--check --check-config <absolute path>`) validates TLS, key and roster membership via `POST /api/agent/check` without sending a sample; exit code 2 means "accepted, waiting for approval". The Agent only permits plain HTTP for loopback Hub URLs.

`Install-ServerPulse.ps1 -Component Hub|Agent -PublishDirectory ... [-InstallDirectory ...] [-HubUrl ...] [-CheckOnly]` registers/updates the Windows services (elevated Windows PowerShell 5.1). `artifacts/` is git-ignored and holds local publish outputs. Releases are built by CI from a `v*` tag (see Release below).

## Architecture

Three projects in `src/`:

- **ServerPulse.Contracts** — the wire format shared by both sides. `MetricSample` and nested records, a source-generated `MetricJsonContext` (camelCase, `UnmappedMemberHandling.Disallow`, nullable annotations respected, UTC-`Z`-only timestamps), and `MetricValidation`, which the Hub runs on every ingest.
  - **Schema versioning matters**: the Hub accepts `schemaVersion` 1 and 2. v2 added `thermal`, `diagnostics` and `vms[].vmId`; both `MetricJson.ReadIngestAsync` and `MetricValidation.Validate` reject those fields on v1 payloads. Because unknown members are disallowed, any new field breaks older Hubs — add it as optional/nullable, gate it on a schema version, and update both the reader and the validator. Old Agents must keep working against a new Hub (the README documents v1↔v2 rollback).

- **ServerPulse.Agent** (Worker SDK, `net10.0-windows`, `AllowUnsafeBlocks`) — pipeline of hosted services:
  - `SamplingWorker` calls `WindowsMetrics.Collect` every `SampleIntervalSeconds` (1–14) and writes into a bounded `Channel<MetricSample>` of capacity 1 with `DropOldest`; `PublishingWorker` drains it and POSTs to `/api/ingest`. Stale samples are dropped, never queued, so a slow Hub can't cause backlog.
  - Role workers (`HyperVWorker` via WMI `root\virtualization\v2`, `CounterRoleWorker` for SQL/SMB counters, `ThermalWorker`) run on the slower `RoleIntervalSeconds` (15–30) and are registered only when their `Enable*` flag is set. They publish into `RoleSnapshots` (lock-free `Volatile` swaps), which the fast sampler reads and embeds in each sample. Modules start with status `"warmingUp"`.
  - Performance counters go through a hand-rolled P/Invoke PDH wrapper (`PdhQuery`/`PdhCounter`), not `System.Diagnostics.PerformanceCounter`. Collection failures are reported as `MetricDiagnostic` entries inside the sample (via `CollectionDiagnostics`) rather than only logged.
  - All workers derive from `AgentWorker`, which on an unhandled exception logs critical and calls `Environment.Exit(1)` when running as a service (deliberate: on .NET 10 a faulted worker otherwise lets the host exit with success, defeating service recovery). The Hub has the equivalent `RecoverableHubWorker`.

- **ServerPulse.Hub** (Web SDK) — everything is wired in `Program.cs` as minimal-API endpoints:
  - Write endpoints require `X-Api-Key` (shared or per-node key, see Keys under Conventions) (compared as SHA-256 hashes with `FixedTimeEquals`), JSON content type, and ≤64 KiB bodies. Read endpoints and the dashboard are unauthenticated.
  - `NodeStore` is the central singleton: one `lock` guards all per-node state (`Node` with 1-hour sample history, `HourlyHistory`, `RoleHistoryObservations`, `NodeAlerts`) plus the set of SSE subscriber channels (max 32 clients). `Ingest` updates state and broadcasts to subscribers inside the lock; alert transitions are written to the log after releasing it. Time comes from an injected `TimeProvider` (monotonic timestamps for offline/retention logic, UTC for display).
  - Alert thresholds come from `Hub:Alerts` (`AlertOptions`, validated at startup). Defaults: offline after 15 s, offline alert after 120 s (`OfflineAlertAfterSeconds`; per computer `AlertThresholds.OfflineAlert = false` turns it off), 60 s startup grace, CPU >85% for 60 s / clears ≤80% for 30 s, memory >90% / ≤85% with the same durations, drive >85% / ≤80%, services alert after two stopped readings. Agent `SampleIntervalSeconds` (capped at 14) must stay below the offline threshold. The dashboard highlights readings above the same `RaisePercent` values (sent as `thresholds` in the SSE snapshot). Each saved hour stores the CPU threshold it was measured against (`HourBucket.CpuThresholdPercent`; hours from before this existed read as 85% and the old `cpuAbove85Seconds` property is still read, never written). Alert transitions go to the Windows Application event log (source `ServerPulse.Hub`) via a logging filter on the `NodeStore` category.
  - `AlertCenter` holds active alerts, mutes and the last 100 finished alerts, saved in `data/alerts.json` and restored at start without notifying again. All alerts go through it, including ping alerts (`StoreAlertNotifier` → `NodeStore.Publish`); a muted alert is tracked but not passed to the notifier. Administrators mute with `POST /api/admin/alerts/mute` and `/unmute`.
  - `DiscordNotifier` (registered only when `Hub:Notifications:DiscordWebhookUrl` is set, otherwise `NoAlertNotifier`) receives transitions from `NodeStore` outside the lock and posts them in batches. Delivery is best effort; the webhook URL is a secret and must not be logged.
  - `HistoryPersistence` saves/restores hourly summaries to `Hub:HistoryPath` (default `data/hourly-peaks.json` beside the exe); if saving fails the store flags storage as unavailable and the dashboard shows it. `HistoryMaintenance` advances hour buckets.
  - `/api/stream` (`Dashboard.StreamAsync`) is Server-Sent Events: an initial `snapshot`, then `sample`/`status`/`alert` events, `alerts` (the full alert state after any change) and heartbeats. Hub JSON responses use the source-generated `HubJson.Context` in `Dashboard.cs` — new response types must be added there as `[JsonSerializable]`.
  - **Dashboard assets are embedded resources**, not static files: `wwwroot/*` is compiled in with logical name `ServerPulse.Web.<file>` and each file is mapped explicitly in `Dashboard.MapAssets`. A new asset needs a `MapAsset` line or it will 404. `DashboardAssetTests` fails if an embedded asset is not served. Frontend is plain ES modules (`dashboard.js` imports `operations.js`) with vendored Chart.js; no npm/build step.
  - **Theming**: all colors are tokens in `dashboard.css` (a dark palette, plus a light palette used by `prefers-color-scheme` or `data-theme="light"`). `theme.js` is a small classic script that applies the saved theme before paint and fires `themechange`, which recolors the Chart.js charts. Add colors as tokens in every palette, never as raw hex. Touch targets use `--tap-size` (44px, 36px from 48rem). The 5-second redraw timer skips hidden tabs.

## Conventions

- `Directory.Build.props` holds the product `<Version>`, nullable, implicit usings, embedded PDBs, lock files (`RestorePackagesWithLockFile`), `RuntimeIdentifiers=win-x64` and `EnableSingleFileAnalyzer`. The last two keep the implicit ILLink pack in every restore so a locked self-contained single-file publish matches the lock files; do not remove them.
- Packages are locked: commit the `packages.lock.json` changes whenever a package reference changes (`dotnet restore ServerPulse.slnx`). CI restores with `--locked-mode`. `nuget.config` allows only nuget.org.
- Keys: `Hub:ApiKey` is the shared key; `Hub:NodeKeys:<host>` optionally gives a roster node its own key (`ApiKeys` class). Both need 16+ printable ASCII characters and all keys must be distinct. Auth runs in two steps: the header must hold some known key, then after the body is parsed the key must authorize that hostname (a node with its own key rejects every other key with 401).
- TLS: the shipped Hub settings set `Hub:Tls:SelfSigned`; `HubCertificate` creates a 10-year ECDSA certificate in `data/hub-certificate.pfx` (ACL restricted, never regenerated when unreadable) and writes its fingerprint to `data/hub-certificate.sha256`. Agents pin that SHA-256 with `Agent:HubCertificateSha256` (`HubClient.Create`), which replaces chain and hostname validation. Any `urls` or `Kestrel:Endpoints` setting disables the self-signed listener. The installer trusts a loopback Hub certificate for its own probes and opens the port to the local subnet only. Tests set `Hub:Tls:SelfSigned=false`.
- Installers: `installer/ServerPulse.iss` (Inno Setup, one wizard per component via `/DComponent=Hub|Agent`) only collects values and runs `Install-ServerPulse.ps1` from a temp folder; keep logic in the script so both paths stay identical. The Hub writes `data\install-code.txt` (`SP1.` + base64url JSON of url, key and fingerprint, ACL restricted) and gives the same code to administrators through `POST /api/admin/install-code`; never add it to the Manage state, a log, a command line or script output (`InstallerSecretTests`). The wizard passes it with `-InstallCodeFile`, a restricted file that is deleted after reading; `-InstallCode` applies it to the Agent settings. Built-in service accounts are set with `sc config obj=` because `New-Service -Credential` needs a password.
- Protected folders: `C:\ProgramData` lets every user create files, so nothing elevated may write to a folder there without the `#region Protected folders` functions (SYSTEM and Administrators only, set while creating it; links and foreign folders are moved aside). The region is copied into every script that needs it and must stay identical. `ScriptSandbox` in the tests runs the real scripts in Windows PowerShell with fake services and temp folders.
- JSON serialization uses source-generated contexts everywhere (`MetricJsonContext`, `HubJson.Context`); don't introduce reflection-based `JsonSerializer` calls.
- Configuration is standard .NET: `appsettings.json` beside the exe (excluded from the single-file bundle) overridden by env vars such as `Hub__ApiKey`, `Agent__ApiKey`, `Kestrel__Endpoints__...`. Hub HTTPS/LAN binding is configured through a top-level `Kestrel` section (see README).

## Release

Bump `<Version>` in `Directory.Build.props`, add a `## [x.y.z]` section to `CHANGELOG.md`, commit, then `git tag vX.Y.Z` and `git push origin vX.Y.Z`. `.github/workflows/release.yml` stops if the tag and version differ, restores locked, runs the tests, publishes with `Publish.ps1`, zips Hub and Agent (each with `Install-ServerPulse.ps1`) and publishes the GitHub Release directly, so pushing the tag is the release. `Publish.ps1` runs a normal restore, so run it with the lock files committed and unchanged. Dependabot PRs get their lock files regenerated by `dependabot-lockfiles.yml`, which also starts CI on the branch (a `pull_request` run for the bot's own commit cannot start, so the workflow deletes that placeholder).

## Verification rules

- Code changes: build and run `dotnet test ServerPulse.slnx`; report compile and test results separately from runtime checks you did not perform.
- Dashboard changes cannot be proven by the tests; list the browser checks a person still needs to do (see [docs/ROADMAP.md](docs/ROADMAP.md)).
- Docs-only changes: run `pwsh scripts/check-docs.ps1`; do not build.
- Sign-in: `UserStore` (`data/users.json`, PBKDF2, ACL restricted), `SetupCode` (`data/setup-code.txt`, one use), `LoginThrottle`, cookie auth with an `Admin` and a `Viewer` policy, and `AdminApi` (`/api/auth`, `/api/admin`; changing requests need `X-ServerPulse-Request: 1`). `Hub:DataPath` (default `data`) holds all of it; tests point it at a temp folder. `access.js` is the sign-in and Manage UI; sign-in or sign-out reloads the page. Do not log passwords, hashes or the setup code.
- Schema versions: the Hub accepts `schemaVersion` 1 to 4. v3 added `gpus`, `physicalDisks` and `extras`; v4 added `system` (Agent version, addresses, boot time, battery) and the drive fields `interface`, `firmware` and `startStopCycles`. `MetricJson.ReadIngestAsync` and `MetricValidation.Validate` reject newer fields on older versions; new Agents send 4, so an older Hub must be updated first.
- Dashboard: two views chosen by the address hash (`#/` overview, `#/node/<name>` detail; see `routeHost`, `applyRoute` in `dashboard.js`). `ping.js` draws the network checks. Every new `wwwroot` file needs a `MapAsset` line in `Dashboard.cs`.
- Sensors: `HardwareMonitor` (LibreHardwareMonitorLib) runs in `HardwareWorker`; CPU values go to `system.sensors`, GPU temperature/power/fan/clock are merged into the Windows `GpuMetrics` by adapter name in `ExtraSnapshots`. The library must never be touched from the sampling path, and every library call is wrapped so a driver error cannot stop the service (`AgentWorker` exits the process on an unhandled error).
- Updates: `UpdateService` (GitHub release check, hash-verified package cache, in-memory queue) serves `UpdateWorker` in the Agent, which unpacks the zip and runs a short PowerShell script that swaps files and rolls back. The self-swap cannot be tested from an agent session (services must not be launched); test the download, checksum and rollback pieces only.
- Hub self-update: `UpdateService.RequestHubUpdateAsync` stages a verified zip and a request in `data/updates`; `Apply-HubUpdate.ps1` runs as SYSTEM from the "ServerPulse Hub Updater" task (registered in `Install-ServerPulse.ps1`), treats everything in the data folder as untrusted and copies only `ServerPulse.Hub.exe`. Never let it copy scripts: it would later run them as SYSTEM. The real swap needs an elevated machine, so tests cover staging, validation and the script's refusals only.
- Ping: `PingTargets` (data/ping-targets.json), `PingPolicy` (allowed ranges) and `PingWorker`; results enter history under the pseudo host `ping` with keys `ping:<id>:ms|loss`.
- New connections: `ConnectMonitor.cs` holds `ConnectTargets` (data/connect-targets.json; no file means the defaults), `TcpConnector` (one new socket per attempt, never pooled or retried), `ConnectCause` (what kind of drop it looks like, using `PingWorker.States`) and `ConnectWorker`; `connect.js` draws them. History uses the pseudo host `connect` with keys `connect:<id>:ms|fail` and `connect:<id>:<reason>`, the last written only when that reason occurs. Alerts of both network checks name a target, not a computer: use `AlertCenter.IsNetworkCheck`, never a comparison with one type. Tests must set `Hub:Connect:Enabled=false` (as `HubFactory` does) so they never reach the internet.
- History: `HistoryStore` (SQLite, `data/serverpulse.db`, one `rollup` table, tier 60 and 600) folds each accepted sample into one-minute buckets in memory (`IMetricHistory.Record`, called by `NodeStore.Ingest` with the canonical roster name) and a worker flushes finished minutes, builds ten-minute rows and prunes. Metric keys: `cpu`, `mem`, `disk:<drive>:read|write`, `net:<adapter id>:down|up`; add new metrics as new keys, the schema does not change. Connections are unpooled so temp folders can be deleted. The dashboard keeps view choices in `prefs.js` (localStorage); new pickers should save through it.
