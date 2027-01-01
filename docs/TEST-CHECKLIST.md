# Test checklist

What the automated tests cannot show: real services, real drives, real updates and real browsers. Updated for 3.9.0 (2027-01-01).

Sections 1 to 3 are to do now. Section 4 is only for changes to that part of the program. Tick an item with the version and date you saw it, and delete it once it has no more use.

## 1. Every release

- [ ] Before publishing the draft: run the Hub setup from `artifacts\release\<version>` on the Hub computer. The dashboard opens, and accounts, computers and history are still there.
- [ ] After publishing: Manage > Updates > **Check now** shows the version. Update one Agent from the dashboard, wait until its card shows the new version, then update the others.
- [ ] GPU, drive and CPU temperature readings are still there on a computer that had them.

## 2. New in 3.9.0

- [ ] Update the Hub and one Agent. Within a minute the overview shows **Power**, and that computer's page has a Power tile and chart.
- [ ] After all Agents are updated, **Open power use** lists every computer, or names it under "No power reading". Note which ones have no processor reading; virtual machines usually have none.
- [ ] In **Manage > Power** enter your price, and another one for a computer in another place or on another plan. The costs on the power page follow.
- [ ] After a full day, today and yesterday look plausible. If you have a meter for the wall socket, compare one computer and set its **Rest (watts)** to the difference.
- [ ] A computer that was switched off for hours adds nothing for that time.
- [ ] A viewer sees the power page, but not **Manage**.

## 3. Still open from earlier releases

- [ ] **3.8.0:** after the Hub update, **Open full history** on the overview shows the alerts from before the update.
- [ ] **3.8.0:** before the next router restart, choose **Pause alerts** for the network checks. No notification arrives, and afterwards the entries are marked as expected with your note.
- [ ] **3.8.0:** edit an old router restart: add a note, tick **Expected** and the box for the alerts around it. All of them turn grey and leave the totals.
- [ ] **3.8.0:** a viewer sees the history, but no **Edit** and no **Pause alerts**.
- [ ] **3.7.2:** in an administrator PowerShell on one Agent computer, run the `Get-ServerPulse.ps1` of the release with `-Component Agent -Action Update`. It updates, and no `ServerPulse-setup-` folder is left in `C:\ProgramData`. Do this before **Update all**: it needs a computer that still has the older version.
- [ ] **3.7.2:** restart an updated Agent, then look as an administrator in `ServerPulse.Agent` under `C:\Windows\SystemTemp\.net` and `C:\Windows\Temp\.net`: no new folder. Folders from older versions can be deleted.
- [ ] **3.7.2:** sign out and in again with your old password. Another browser signed in to the same account has to sign in once more.
- [ ] **3.7.2:** with "Require a sign-in" on, open the dashboard as a viewer and remove that account in Manage. The open page asks for a sign-in within about 15 seconds.
- [ ] **3.7.2:** run the Agent setup on a computer without PawnIO and tick its page. The driver installs, and no `ServerPulse-PawnIO-` folder is left in `C:\ProgramData`.
- [ ] **3.7.1:** on a PC with an AMD card, press Win+Ctrl+Shift+B. The Agent service keeps running and the GPU readings return.
- [ ] **3.7.0:** during the next real connection drops the alert for occasional drops appears, and on a normal day it stays silent.
- [ ] **3.6.0:** run the Agent setup on one computer and clear **Let the Hub update the Agent on this computer**. The other settings are kept. At the next release that computer does not update, and after five minutes Manage says that it has not asked.
- [ ] **3.6.0:** signed in to the Hub computer as a normal Windows user, `C:\ProgramData\ServerPulse` cannot be opened. As an administrator: no log in it contains `SP1.` followed by a code, and there is no `C:\ProgramData\ServerPulse.old-...` folder (look inside before deleting one).
- [ ] **3.6.0:** enter a wrong install code in the Agent setup: one plain sentence, nothing installed. The right code then works on the same page.
- [ ] **3.6.0:** change the shared key as described in the [README](../README.md#change-the-shared-key). Every Agent goes offline and comes back with the new install code.
- [ ] GPU readings on a computer with an NVIDIA card.

## 4. After a change to one part

### Setup wizards

- [ ] New Hub: the setup shows the setup code, and with it the first administrator can be created.
- [ ] Setup over an existing install: the progress bar moves, the window stays responsive, and the last page says that the service is running.
- [ ] **Change Hub address, port, or network access** with another port: the wizard says that Agents need the new install code, and the firewall rule has the new port.
- [ ] With the Tailscale option, a phone on Tailscale opens the dashboard.
- [ ] The Start Menu entry and the desktop shortcut open the dashboard.
- [ ] Uninstall and install again.

### Updates

- [ ] The Hub updates itself from the dashboard, which reconnects with the new version. `C:\ProgramData\ServerPulse\update.log` has a line with "[hub] ok".
- [ ] In Windows Sandbox: a build that exits at once is rolled back, for the Hub and the Agent.
- [ ] In Windows Sandbox, with throwaway keys: a release that is unsigned or signed with another key is refused.

### Sensors

- [ ] `ServerPulse.Agent.exe --probe` from an administrator terminal shows GPU, drives with temperature, hours and wear, addresses, and CPU temperature where PawnIO is installed.
- [ ] The dashboard shows the same values. Without PawnIO, the Temperatures panel says what is missing.

### Dashboard (phone and desktop, dark and light, English and Japanese)

- [ ] Overview: bars turn amber and red near and above the alert level, offline cards are grey, and groups and order from Manage are kept.
- [ ] The filter (Ctrl+K, Esc clears it) and the list view work.
- [ ] A card opens its detail page. Back returns to the overview, and a refresh or bookmark stays on the detail page.
- [ ] The 1 h, 24 h, 7 d and 30 d ranges, the Average / Max picker and the tooltips work. The pickers keep their choice after a refresh.
- [ ] Nothing scrolls sideways on a phone except the drive tables.

### Manage, alerts and network checks

- [ ] Approve, rename, group, reorder and remove a computer. The overview follows and keeps it after a Hub restart.
- [ ] Set the CPU alert level of one computer to 20 %: an alert appears after a minute. Clear the box to restore the default.
- [ ] A viewer sees the dashboard but cannot open Manage.
- [ ] A ping to an unused address on your network shows Down, raises an alert after three checks and clears when you remove it. A public address that is not allowed is refused with a plain message.

## 5. Known gaps (not bugs)

- Drive temperature, wear and hours can stay empty when the Agent does not run as LocalSystem or elevated.
- CPU temperature needs PawnIO and a LocalSystem or elevated Agent; some chipsets may still report nothing.
- Power use covers the processor, the graphics card and your estimate for the rest, not the real use at the wall socket. Computers without a Windows energy meter have no processor reading.
- The setups are not signed with a Windows certificate, so SmartScreen warns.
- Notification channels other than Discord (ntfy, Telegram, email, webhook) are postponed; see the [roadmap](ROADMAP.md).
