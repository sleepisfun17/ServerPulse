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
- [ ] Add a made-up address on your LAN (for example 192.168.17.250): it shows Down; after three checks an alert reaches Discord (if configured) and the Windows Application log, and one more when it recovers.

## 6. Update from the Hub (needs a second, newer published release)

The Hub only offers a *published* release newer than itself, and Agents only trust one that has `SHA256SUMS.txt`. So this test needs a real 3.0.1:

- [ ] Publish v3.0.0 (draft > publish), install it everywhere, then bump to 3.0.1 and publish that as well.
- [ ] Manage > Updates > **Check now** shows 3.0.1 and an "Update available" badge appears on every card.
- [ ] Update the Hub with its wizard first, then press **Update** on one spare Agent. Within two minutes its card shows the new version; `C:\ProgramData\ServerPulse\update.log` says "Update finished."
- [ ] Failure case: stop the Agent service manually right after pressing Update on another spare computer is not a valid test. Instead break a copy deliberately (a 3.0.1 build whose exe exits immediately) only if you want to see the rollback; the log should say it restored the previous version.
- [ ] Then press **Update all**.

## 7. Known gaps (not bugs)

- Drive temperature, wear and hours stay "—" unless the Agent runs as LocalSystem or elevated.
- CPU and most GPU temperatures need LibreHardwareMonitor and PawnIO, not built yet.
- The ping-down alert goes to Discord and the Event Log only; it is not in the dashboard Alerts list.
- Notification channels other than Discord (ntfy, Telegram, email, webhook) are planned for the next release.
