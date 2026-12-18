# Roadmap

Start here when picking up work.

## Waiting for a person

- Review the `v2.0.1` draft release (both zips present, notes correct), install the Hub zip on a test machine, then publish it. The `v2.0.0` tag and draft were removed; its changelog section stays as the history of the first 2.x features.
- Open the dashboard in light and dark at phone and desktop width. Check node card selection, badges, chart colors, the header toggle and the taller selects.
- Give one Agent its own `Hub:NodeKeys` key and confirm it reports while the shared key is rejected for that node.
- (Optional) Send a real alert to a Discord webhook and a recovery message.
- Run the Agent with each role enabled (Hyper-V, SQL, file server, thermal) on the matching machine.
- Publish the 2.0.1 draft so the README download link at the GitHub Releases page works.
- Release a version that includes the wizards (the next tag), then on a test machine run the Hub wizard, copy its install code, run the Agent wizard and confirm the Agent shows Online. Also check the firewall rule, the SmartScreen warning text and uninstall. None of this has been run: the wizards only compiled, and the installer paths for a built-in service account, the Agent fingerprint check and the firewall rule were not exercised.

## Plan: a Windows replacement for Beszel

Decided 2026-12-18: Windows only (use Beszel for any Linux box), LAN only (no internet exposure), one admin plus read-only viewing, updates applied manually. Discord stays but is hidden (docs moved to [notifications.md](notifications.md); later under Settings → Notifications, collapsed). Each phase ships as its own release.

1. **Setup without certificate work (done in the Unreleased changelog: self-signed Hub certificate, fingerprint pinning, installer firewall rule; setup wizards and a single install code are built too; they were compiled but never run end to end, see the list above).** The Hub creates a self-signed HTTPS certificate on first run; Agents pin its SHA-256 fingerprint (like Beszel's SSH key), so no CA, trust store or `Kestrel` editing. Inno Setup wizards for Hub and Agent (Agent asks for the Hub address and key, or one pasted install code). Unsigned, so SmartScreen warns.
2. **Login and roles.** First visit creates the admin account. Admin changes settings; viewing is either open to the LAN (default) or needs a viewer login, an admin switch. Viewer accounts are created by the admin and can only see dashboards. Password hashing, rate-limited sign-in, secure cookies. Agents keep key auth.
3. **Manage machines in the UI.** Settings and the machine roster move from `appsettings.json` into SQLite under the Hub's data folder; `appsettings.json` keeps only bootstrap values (port, data path). "Add machine" generates a per-node key and an install command or install code. Rename, remove and pause machines. Agents detect their roles (Hyper-V, SQL, file server) instead of configuring them; migration imports existing `Hub:Nodes`, `Hub:NodeKeys` and alert settings once.
4. **Updates.** The Hub checks GitHub releases and shows "Update available". Agents fetch new builds from the Hub (only the Hub talks to GitHub); one click per machine in the admin UI, hash checked, installer rollback kept. `scripts/Get-ServerPulse.ps1` remains for manual installs.
5. **History and metrics.** Samples persist in SQLite with downsampling: about 30 days, chart ranges 1 h / 24 h / 7 d / 30 d, survives Hub restarts. Add network and disk I/O, GPU, and top processes. The SSE snapshot sends only the visible range (fixes the 11.7 MiB snapshot noted below).
6. **Alerts in the UI.** Per-machine thresholds editable by the admin; notification channels (Discord, then ntfy or email) under a collapsed Settings section.

## Open work

- `NodeStore` lock cost was measured on 2026-12-17 (release build, 20 nodes with a full hour of samples): `Subscribe` holds the lock about 1-2 ms, an ingest about 2 microseconds and `GetNodes` 7 microseconds, so the single lock is not a bottleneck and was left alone. The real cost of an SSE connect is the initial snapshot: about 11.7 MiB of JSON and 50-80 ms CPU per client at 20 nodes (roughly 1.7 MiB and under 10 ms at 3 nodes), serialized outside the lock for each client. If nodes grow well beyond a handful, cache the serialized history for a second or send it in a smaller window before changing the lock.
- Read endpoints are unauthenticated and `/api/stream` allows 32 clients with no per-address limit.
- P/Invoke uses `DllImport` and raw `IntPtr` counter handles; migrate to `LibraryImport` only if AOT or trimming becomes a goal.

## Known limits

- Windows-only; Agents and the Hub are unsigned self-contained win-x64 executables.
- Detailed samples are kept in memory for one hour and are lost on Hub restart; only hourly summaries persist (seven days).
