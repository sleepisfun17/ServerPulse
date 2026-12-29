# 3.0.0 test checklist (home server and your PC)

Everything below was built and checked with unit tests and a console Hub plus the real Agent. The items here are what could not be checked from there: real installs, real drives, a real update, the real browsers. Tick them in order; stop and report at the first failure.

Installers: `artifacts\installers\ServerPulse-Hub-Setup-3.0.0.exe` and `ServerPulse-Agent-Setup-3.0.0.exe` (rebuild first if the code changed since: `Publish.ps1`, then the two ISCC commands in the release workflow).

## 1. Install the Hub (home server)

- [ ] Run the Hub wizard over the existing install. The Ready page shows a progress bar and step text, and the window stays responsive.
- [ ] The wizard ends with "verified at https://localhost:<port>/". Accounts and computers are still there (the `data` folder is kept).
- [ ] Change the port (for example 7150) with **Change Hub address, port or network access**. The wizard warns that Agents need the new install code. `Get-NetFirewallRule -DisplayName "ServerPulse*"` lists the new port.
- [ ] Tick the Tailscale option; from a phone on Tailscale `https://<tailscale address>:<port>/` opens the dashboard.
- [ ] The Start Menu has **ServerPulse Dashboard** and opens the dashboard; the optional desktop shortcut works. The icon appears on the exe, the wizard and the browser tab.
- [ ] Uninstall and reinstall once; the Agents reconnect after you paste the install code from `data\install-code.txt`.

## 2. Install the Agent (your PC and one more)

- [ ] Run the Agent wizard. Pasting a wrong code gives one plain sentence and stays on the same page; the right code installs.
- [ ] The computer shows up under **Manage > Computers > Waiting for approval** (or is already listed); approve it.
- [ ] Within a minute the card shows live bars. Open `ServerPulse.Agent.exe --probe` from an **administrator** terminal and check: GPU, five drives with temperature, hours and wear, start/stop cycles, battery (laptops), Agent version, addresses. Send me the output if anything looks wrong.
- [ ] Windows service `ServerPulse.Agent` runs as LocalSystem; drive temperatures appear in the Temperatures panel and the Physical drives table.

- [ ] Temperatures: with PawnIO installed (the wizard page, or `winget install namazso.PawnIO`) and the Agent running as LocalSystem, `--probe` from an administrator terminal lists "CPU package" and "CPU hottest core"; the card shows a Temp bar, the detail page a Temperature chart with a CPU entry. On a machine without PawnIO the Temperatures panel explains what is missing. Tick the PawnIO page once on a spare Agent PC and confirm the install log line "PawnIO installed." (the silent switches `-install -silent` come from the PawnIO setup's package listings, not its own documentation).
- [ ] GPU temperature, power and fan show on the Graphics panel and in the Temperature chart (confirmed on the RX 9070 XT here; check an NVIDIA card if you have one).

## 3. Dashboard (phone, laptop and your PC, dark and light)

- [ ] Overview: bars turn amber and red as a reading nears or passes the computer's alert level; offline cards grey out; groups and order from Manage are respected.
- [ ] Filter box (appears at 3+ computers): typing filters, Ctrl+K focuses it, Esc clears it. List view toggle works on a wide screen and is absent on a phone.
- [ ] Click a card: the detail page opens at `#/node/<name>`; Back (browser and the link) returns to the overview and the card keeps focus; refreshing keeps you on the detail page; a bookmarked link works.
- [ ] Detail: header shows IP, OS, CPU, RAM, uptime, Agent version; summary strip; GPU, Temperature, Network and Disk pickers keep their choice after a refresh (and the network picker defaults to the real adapter, not the Hyper-V switch).
- [ ] 24 h, 7 d, 30 d ranges (after the Hub has run a day): Average / Max picker changes the lines; the Memory `%` / `GB` switch works; hover tooltips show every line.
- [ ] Nothing scrolls sideways on a phone except the two drive tables, and there is no stray scrollbar on the Manage tabs.

## 4. Manage (administrator)

- [ ] Tabs: Computers, Network checks, Accounts, Updates, Settings. Each action works without leaving the tab; Remove and Update all ask in a themed dialog.
- [ ] Alert levels: set CPU 20% on one computer; its bar goes red above 20% and an alert fires after a minute. Clear the box to restore the default. The bell on the card opens the same editor.
- [ ] Group and reorder two computers; the overview follows and keeps it after a Hub restart.
- [ ] Accounts and "Require a sign-in" behave as in 2.2 (viewer cannot reach Manage).

## 5. Network checks

- [ ] Add the router and 1.1.1.1; both show Up with a latency and the chart fills over a few minutes.
- [ ] A public address such as 93.184.216.34 is refused with a plain message.
- [ ] Add a made-up address on your LAN (for example 192.168.1.250): it shows Down; after three checks an alert reaches Discord (if configured) and the Windows Application log, and one more when it recovers.

## 6. Update from the Hub (needs a second, newer published release)

The Hub only offers a *published* release newer than itself, and since 3.6 both only trust a signed one. So this test needs a real newer release (3.0.1 in the original run):

- [ ] Publish v3.0.0 (draft > publish), install it everywhere, then bump to 3.0.1 and publish that as well.
- [ ] Manage > Updates > **Check now** shows 3.0.1 and an "Update available" badge appears on every card.
- [ ] Update the Hub with its wizard first, then press **Update** on one spare Agent. Within two minutes its card shows the new version; `C:\ProgramData\ServerPulse\update.log` says "Update finished."
- [x] Failure case: a build whose exe exits immediately was rolled back in Windows Sandbox on 2026-12-25; the log says the previous version was put back.
- [ ] Then press **Update all**.

## 6b. Update the Hub from the dashboard (3.0.2 and later)

- [ ] Run the 3.0.2 Hub setup once; "ServerPulse Hub Updater" appears in Task Scheduler (runs as SYSTEM, repeats every minute) and `hub-updater.txt` exists in the install folder.
- [ ] With a newer published release (3.0.3), Manage > Updates shows **Update the Hub to 3.0.3**. Press it: the page says it is ready, the dashboard disconnects for about half a minute, reconnects, and the Hub version is the new one. `C:\ProgramData\ServerPulse\update.log` has "[hub] ok".
- [x] Rollback: a broken build was rolled back by the real task in Windows Sandbox on 2026-12-25 ("[hub] restored" in the log). The message on the Updates tab was not looked at.

## 8. Security fixes after 3.5.0

- [ ] Run the Hub **setup** (not the dashboard update) over 3.5.0. Sign in as a normal Windows user on the Hub computer: `C:\ProgramData\ServerPulse` cannot be opened. As an administrator: no log there contains `SP1.` followed by a code.
- [ ] No folder named `C:\ProgramData\ServerPulse.old-...` is left. If there is one, look at it before deleting it.
- [ ] If the dashboard was open to everyone, it still is, and **Manage** shows a notice whose button turns the sign-in on.
- [ ] Before updating the Hub by setup, or with the program alone replaced: Manage > Updates says the updater is from an older version. After the setup the message is gone.
- [ ] Update one Agent from the dashboard. Two minutes after it is back, `ServerPulse-update` is gone from `C:\Windows\SystemTemp` and `C:\Windows\Temp`.
- [ ] Agent setup with a wrong install code: one plain sentence, nothing installed; the right code then works on the same page.
- [ ] Change the shared key as described in the README; every Agent goes offline and comes back with the new install code.

## 9. First signed release

In this order. Versions up to 3.5.0 cannot check signatures, so this one step is still made the old way.

- [x] Create the keys on your PC: `pwsh scripts/New-SigningKey.ps1`. Copy both `.pem` files to a safe place away from the PC, keep the passphrase somewhere else (a password manager), delete `spare.pem` from the PC, commit the three changed files (never a `.pem` file).
- [x] Set the version and the changelog section, merge to `main`, push, wait for green CI, then run `pwsh scripts/Sign-Release.ps1`. The draft on GitHub has two zips, two setups, `manifest.json`, `manifest.json.sig`, `SHA256SUMS.txt` and `Get-ServerPulse.ps1`.
- [x] Run the Hub setup from `artifacts\release\<version>` on the home server and look at the dashboard. Only then publish the draft.
- [x] Manage > Updates > **Check now** shows no error. Update one spare Agent, then the others.
- [ ] Run the Agent setup on one computer and clear **Let the Hub update the Agent on this computer**; the other settings are kept.
- [x] With the next release: the Hub updates itself from the dashboard, and an Agent updates from the dashboard (3.6.0 to 3.7.0, Hub and four Agents).
- [ ] With a later release: the computer with updates turned off does not update. After five minutes Manage says that it has not asked.

## 10. Security fixes in 3.7.2

- [ ] Update the Hub and one Agent from the dashboard. Both services run and the GPU and drive readings are still there.
- [ ] After the Agent restarts, no new folder appears in `ServerPulse.Agent` under `C:\Windows\Temp\.net` or `C:\Windows\SystemTemp\.net`. Folders from older versions can be deleted.
- [ ] Sign out and in again with your old password. Another browser signed in to the same account has to sign in once more.
- [ ] Open the dashboard as a viewer, then remove that account in Manage: the open page asks for a sign-in within about 15 seconds.
- [ ] Run the Agent setup on a computer without PawnIO and tick its page: the driver installs, and no `ServerPulse-PawnIO-` folder is left in `C:\ProgramData`.
- [ ] In an administrator PowerShell, `scripts/Get-ServerPulse.ps1 -Component Agent -Action Update` still works on one computer and leaves no `ServerPulse-setup-` folder in `C:\ProgramData`.

## 7. Known gaps (not bugs)

- Drive temperature, wear and hours stay "—" unless the Agent runs as LocalSystem or elevated.
- CPU temperature needs PawnIO and a LocalSystem or elevated Agent; some chipsets may still report nothing.
- Notification channels other than Discord (ntfy, Telegram, email, webhook) are postponed; see the roadmap.
