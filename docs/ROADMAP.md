# Roadmap

Start here when picking up work.

## Waiting for a person

- Review the `v2.0.1` draft release (both zips present, notes correct), install the Hub zip on a test machine, then publish it. The `v2.0.0` tag and draft were removed; its changelog section stays as the history of the first 2.x features.
- Open the dashboard in light and dark at phone and desktop width. Check node card selection, badges, chart colors, the header toggle and the taller selects.
- Give one Agent its own `Hub:NodeKeys` key and confirm it reports while the shared key is rejected for that node.
- (Optional) Send a real alert to a Discord webhook and a recovery message.
- Run the Agent with each role enabled (Hyper-V, SQL, file server, thermal) on the matching machine.
- Publish the 2.0.1 draft so the README download link at the GitHub Releases page works.
- Release 2.1.2 includes the wizards. On a test machine run the Hub wizard, copy its install code, run the Agent wizard and confirm the Agent shows Online. Also check the firewall rule, the SmartScreen warning text and uninstall. None of this has been run: the wizards only compiled, and the installer paths for a built-in service account, the Agent fingerprint check and the firewall rule were not exercised.

- Release 2.2.0 (sign-in, approval, wizard pre-checks) was tested with the automated tests and a console Hub plus the real Agent `--check`, but the dashboard sign-in and Manage panels were never opened in a browser, and the new wizard pages (Change page, pre-check, retry on failure) were only compiled. Run both wizards on a clean machine and an update over 2.1.3: create the administrator, approve a computer, add a viewer, switch on "Require a sign-in", sign out and in, enter a wrong install code and fix it on the same page, and check the setup-code and dashboard options on the last Hub page.

## Plan: a Windows replacement for Beszel

Decided 2026-12-18: Windows only (use Beszel for any Linux box), LAN only (no internet exposure), one admin plus read-only viewing, updates applied manually. Discord stays but is hidden (docs moved to [notifications.md](notifications.md); later under Settings → Notifications, collapsed). Each phase ships as its own release.

1. **Setup without certificate work (done in the Unreleased changelog: self-signed Hub certificate, fingerprint pinning, installer firewall rule; setup wizards and a single install code are built too; they were compiled but never run end to end, see the list above).** The Hub creates a self-signed HTTPS certificate on first run; Agents pin its SHA-256 fingerprint (like Beszel's SSH key), so no CA, trust store or `Kestrel` editing. Inno Setup wizards for Hub and Agent (Agent asks for the Hub address and key, or one pasted install code). Unsigned, so SmartScreen warns.
2. **Login and roles (done in 2.2.0; never looked at in a browser, see the list above).** First visit creates the admin with a one-time setup code; viewing is open to the LAN by default or needs a viewer login (admin switch); viewer accounts are created by the admin. PBKDF2 hashes, rate-limited sign-in, cookie sessions, `reset-admin` recovery. Agents keep key auth.
3. **Manage machines in the UI.** Done in 2.2.0: Agents wait for approval, then approve, rename (display name) and remove from the dashboard; machines live in `data/machines.json` (JSON, not SQLite, until phase 5 brings it in). Still to do: a per-node key from the UI ("Add machine" with an install code per node), pause, Agents detecting their roles instead of `EnableHyperV` and similar settings, and moving alert settings out of `appsettings.json`.
4. **Updates.** The Hub checks GitHub releases and shows "Update available". Agents fetch new builds from the Hub (only the Hub talks to GitHub); one click per machine in the admin UI, hash checked, installer rollback kept. `scripts/Get-ServerPulse.ps1` remains for manual installs.
5. **History and metrics.** Samples persist in SQLite with downsampling: about 30 days, chart ranges 1 h / 24 h / 7 d / 30 d, survives Hub restarts. Add network and disk I/O, GPU, and top processes. The SSE snapshot sends only the visible range (fixes the 11.7 MiB snapshot noted below).
6. **Alerts in the UI.** Per-machine thresholds editable by the admin; notification channels (Discord, then ntfy or email) under a collapsed Settings section.

## Open work

- `NodeStore` lock cost was measured on 2026-12-17 (release build, 20 nodes with a full hour of samples): `Subscribe` holds the lock about 1-2 ms, an ingest about 2 microseconds and `GetNodes` 7 microseconds, so the single lock is not a bottleneck and was left alone. The real cost of an SSE connect is the initial snapshot: about 11.7 MiB of JSON and 50-80 ms CPU per client at 20 nodes (roughly 1.7 MiB and under 10 ms at 3 nodes), serialized outside the lock for each client. If nodes grow well beyond a handful, cache the serialized history for a second or send it in a smaller window before changing the lock.
- When viewing is open, read endpoints are unauthenticated by design (LAN only); `/api/stream` allows 32 clients with no per-address limit. Viewers cannot change their own password; an administrator sets it.
- P/Invoke uses `DllImport` and raw `IntPtr` counter handles; migrate to `LibraryImport` only if AOT or trimming becomes a goal.

## Known limits

- Windows-only; Agents and the Hub are unsigned self-contained win-x64 executables.
- Detailed samples are kept in memory for one hour and are lost on Hub restart; only hourly summaries persist (seven days).
