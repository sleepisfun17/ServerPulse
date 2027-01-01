# ServerPulse

ServerPulse monitors Windows machines on your LAN. The Agent pushes a sample every five seconds by default. The Hub serves the dashboard, retains one hour of detailed metrics per node in memory, and saves seven days of hourly summaries locally. The live charts start fresh after a Hub restart. The Hourly Peaks tab restores the saved summaries.

## Use the published v2 build

Download `ServerPulse-Hub-<version>-win-x64.zip` and `ServerPulse-Agent-<version>-win-x64.zip` from the [GitHub Releases](https://github.com/sleepisfun17/ServerPulse/releases) page. Each zip contains the executable, its matching `appsettings.json` and `Install-ServerPulse.ps1`. Unzip the Hub package on the Hub machine and the Agent package on each monitored machine. The executables include the .NET runtime.

Choose one Windows machine for the Hub and run an Agent on each machine you want to monitor. If a monitored machine also hosts the Hub, run both components there.

### Setup wizards (easiest)

The release also has two setup programs:

1. Run `ServerPulse-Hub-Setup-<version>.exe` on the Hub computer. It asks for the address the Agents use to reach the Hub (its computer name, or its IP address if other computers cannot resolve the name; give the Hub a fixed IP in your router if you use an IP) and checks that it resolves. It creates the secret key and HTTPS certificate, installs the Hub as a service running as Network Service, and opens the Hub port to the local subnet only. On the last page tick **Show the setup code** and **Open the dashboard** (accept the browser's certificate warning once), then create the administrator account with the setup code. Optionally also show the Agent install code.
2. Run `ServerPulse-Agent-Setup-<version>.exe` on each monitored computer and paste the install code. Both are on the dashboard: sign in as the administrator, open **Manage > Computers** and use **Download Agent setup** and **Copy install code** (the code is also in `data\install-code.txt` on the Hub). The wizard checks the code against the Hub before it installs anything, so a wrong code or an unreachable Hub is fixed on the same page. The code (`SP1.…`) carries the Hub address, key and certificate fingerprint; the Agent installs as a service running as Local System. The computer then appears on the Hub dashboard as **waiting for approval**: sign in as the administrator, open **Manage** and click **Approve**.

Both need an administrator, are unsigned (Windows SmartScreen shows "Windows protected your PC": choose **More info**, **Run anyway**), and re-running a wizard of a newer version updates the install and keeps its settings; tick **Change** on its first page to fix the Hub address or paste a different install code. If the install itself fails, the wizard stays open: click Back to change the settings or Install to try again (the log is in `C:\ProgramData\ServerPulse`, which only administrators can open). The install code contains the Hub's key, so treat it like a password. The wizards call `Install-ServerPulse.ps1`, so the checks and automatic rollback described below still apply. Uninstall from Windows **Installed apps**; the settings and `data` folder stay behind.

### One-command install and update

Each release also carries `Get-ServerPulse.ps1`, which downloads the release zip, checks it against the signed release manifest and runs `Install-ServerPulse.ps1` for you. From an elevated Windows PowerShell prompt:

```powershell
# Hub (generates Hub:ApiKey if you omit -ApiKey and saves it in the installed appsettings.json)
.\Get-ServerPulse.ps1 -Component Hub
# Agent (save the install code from Manage > Computers in a text file first; the script deletes the file after reading it)
.\Get-ServerPulse.ps1 -Component Agent -InstallCodeFile .\code.txt
# Later: see whether a newer release exists, then apply it
.\Get-ServerPulse.ps1 -Component Agent -Action Check
.\Get-ServerPulse.ps1 -Component Agent -Action Update
```

Updates keep the installed `appsettings.json`, and the installer rolls back if the new version does not start. Updating is always manual. The script refuses a release that is not signed with one of the keys it contains, which includes every release up to 3.5.0. That only helps if the script itself is genuine, so keep the copy you have instead of downloading it again each time. The executables have no Windows (Authenticode) signature. Add `-RemoteUpdates Block` when installing an Agent that the Hub must never update. New computers wait on the Hub page until an administrator approves them.

## Build from source

Use the .NET 10 SDK on the build machine. From the solution directory, run:

```powershell
dotnet build ServerPulse.slnx
.\Publish.ps1
```

`Publish.ps1` writes to `artifacts\publish` by default. Pass `-OutputDirectory` to select another location. The Hub executable bundles the dashboard and Chart.js. The Hub unpacks its database library into the temp folder of its service account when it starts; a Hub installed as LocalSystem uses `runtime` beside the program instead. The Agent unpacks nothing.

## Configure the Hub

1. Set `Hub:ApiKey` in the staged Hub settings, or supply `Hub__ApiKey` to the Hub process. Use a random shared key of at least 16 printable ASCII characters without spaces; the Hub refuses to start with a shorter key. Protect the settings and certificate with filesystem permissions.
2. Computers are normally added from the dashboard: an Agent that connects with a valid key waits under **Manage → Waiting for approval** until an administrator approves it (names are stored in `data/machines.json`). `Hub:Nodes` in the settings still works and is merged in at every start, for example to pre-approve machines or give a role label (`Sql`, `HyperV`, `FileServer`); a machine removed from the dashboard stays removed. Windows reports at most 15 characters of a computer name to programs, so a longer name such as `OFFICE-SERVER-01` arrives as `OFFICE-SERVER-0`; the dashboard shows the Agent's full name, or the display name you choose when approving. The Hub shortens roster and node-key names the same way, and rejects two names that become identical. The Hub reads its settings only at start, so restart the service after editing them.
4. HTTPS needs no setup. With the shipped `Hub:Tls:SelfSigned` set to `true` and no `Kestrel` or `urls` listener configured, the Hub creates its own certificate (`data/hub-certificate.pfx`, readable only by SYSTEM, Administrators and the service account) the first time it starts and listens on `https://<computer name>:7043` (`Hub:Tls:Port`). Agents do not trust a certificate authority; they pin the certificate's SHA-256 fingerprint, which the Hub logs at startup and writes to `data/hub-certificate.sha256` (the installer prints it too). The certificate lasts ten years; replacing it changes the fingerprint and every Agent must be given the new one. Browsers show a certificate warning for this certificate; accept it once. The installer opens the port to the local subnet only in Windows Firewall.

   To use your own certificate (for example from an internal CA, or for a browser without warnings), set `Hub:Tls:SelfSigned` to `false` and add a top-level `Kestrel` section alongside `Hub`. Any `Kestrel` or `urls` setting also takes precedence over the self-signed listener. With `SelfSigned` off and no listener, the Hub listens on `http://127.0.0.1:5080` for local testing only.
4. Configure HTTPS with a trusted internal certificate. The default listener is local HTTP at `http://127.0.0.1:5080` for testing. To bind the LAN interface, add the following `Kestrel` section at the top level of the Hub settings, alongside `Hub`.

```json
"Kestrel": {
  "Endpoints": {
    "Lan": {
      "Url": "https://192.168.10.25:7043",
      "Certificate": {
        "Path": "C:\\ServerPulse\\serverpulse.pfx"
      }
    }
  }
}
```

Replace the example address, port, and certificate path for your LAN. If the PFX uses a password, supply `Kestrel__Endpoints__Lan__Certificate__Password` to the Hub process or set `Password` in its protected deployment settings. Restrict inbound TCP access to the selected port and internal subnets in the Windows firewall. Use the certificate's DNS name for the Agent URLs and dashboard. For an internal certificate authority, make sure its certificate chain is trusted by the installer and by the Agent service accounts. Viewing the dashboard needs a sign-in unless an administrator turned that off, and the shared key authenticates write requests.

The default `Hub:HistoryPath` is `data/hourly-peaks.json` beside the Hub executable. The installer grants the Hub service account Modify access to that directory. For a custom directory, create it and grant that account Modify access before installing. The dashboard shows when history is held in memory because local saves are unavailable.

## Configure the Agents

In each Agent's staged `appsettings.json`, set `Agent:HubUrl` to the Hub base URL, for example `https://hub-pc:7043`, and `Agent:HubCertificateSha256` to the Hub certificate fingerprint (64 hex digits; case, colons and spaces are ignored). With a fingerprint set, only that exact certificate is trusted and hostname or CA checks are skipped; leave it empty when the Hub uses a CA-issued certificate. Set `Agent:ApiKey` or `Agent__ApiKey` to the Hub's shared key. Set the role and service names to match the machine.

| Node | `NodeRole` | Enable | `Services` example |
|---|---|---|---|
| `SERVER-VM` | `HyperV` | `EnableHyperV` | `["vmms"]` |
| Actual SQL computer name | `Sql` | `EnableSqlMetrics` | `["MSSQLSERVER"]` |
| `SERVER-FL` | `FileServer` | `EnableFileServerMetrics` | `["LanmanServer"]` |

The flags default to `false`. Enable `EnableThermalMetrics` on a physical host to try the Windows thermal-zone counters at the role sampling interval. The dashboard labels these readings by Windows thermal zone and shows unavailable values when the platform exposes no usable data. For a named SQL instance, use the instance name alone in `SqlInstanceName` and configure the matching Windows service name, for example `MSSQL$SQLEXPRESS`. SQL metrics come from Windows counters and use the Windows process identity. `SampleIntervalSeconds` defaults to 5 and accepts 1–14 seconds. `RoleIntervalSeconds` defaults to 20 and accepts 15–30 seconds.

You can start each executable in a console to verify its connection and permissions. Stop any foreground copies on the deployment machine before registering the services. For same-machine testing, set `Agent:HubUrl` to the loopback HTTP listener and add that machine's hostname to the Hub roster. The Agent uses HTTPS for all other destinations.

## Run as Windows Services

Configure the staged `appsettings.json` before first installation. From an elevated Windows PowerShell prompt, install the Hub first, then run the Agent command on each monitored machine. Replace the staging paths with your own. A Hub with the default self-signed certificate needs no `-HubUrl`. The installer prompts for the service account on first install and preserves the registered account and deployed settings on updates.

```powershell
.\Install-ServerPulse.ps1 -Component Hub -PublishDirectory 'C:\ServerPulse-Staging\Hub' `
    -HubUrl 'https://hub-pc:7043'

.\Install-ServerPulse.ps1 -Component Agent -PublishDirectory 'C:\ServerPulse-Staging\Agent'
```

The default install directory is `%ProgramFiles%\ServerPulse\Hub` or `%ProgramFiles%\ServerPulse\Agent`. Use `-InstallDirectory` to specify an existing or custom install location. Only administrators may be able to change that folder and the folders above it, because the service runs the program in it: a new service is refused in any other folder (new folders directly on a drive usually let every user write), and an existing one gets a warning. Add `-CheckOnly` to probe a running Hub (one that asks for a sign-in counts as running) or validate an Agent connection without installing services. From the Agent directory, `.\ServerPulse.Agent.exe --check` also verifies TLS, the key, and the roster entry using the local settings. The read-only check can use variables from your current shell. Use persistent settings or a machine or service environment for installed services. Installation waits for a fresh sample after the Agent service starts; when the dashboard requires a sign-in the installer cannot see samples, so it only checks that the service keeps running and says so.

Grant each service account the **Log on as a service** right and access to its local counters. The Hub account needs read access to the HTTPS certificate. The Hyper-V Agent account also needs access to the local Hyper-V WMI provider. The installer configures three recovery attempts after unexpected exits. A deliberate service stop leaves the service stopped.

After installation, open the Hub's HTTPS address in a browser. Each Agent should appear **Online** after its first accepted sample.

For upgrades, copy the new publish to a staging directory and rerun the installer with the same install directory. The v2 Hub accepts both ingest versions. Keep the previous executables available for rollback. To roll back to v1, stop each Agent service, restore its saved v1 executable, and restart it. Then stop the Hub service, restore its saved v1 executable, and restart it.

Optional: the Hub can also post alerts to Discord. See [docs/notifications.md](docs/notifications.md).

## API and dashboard

| Endpoint | Behavior |
|---|---|
| `POST /api/ingest` | Accepts version 1 to 5 JSON with `X-Api-Key`. A successful write returns `204`. |
| `POST /api/agent/check` | Checks a JSON `hostname` and `X-Api-Key`. A successful check returns `204` without recording a sample. |
| `GET /api/nodes` | Returns the approved roster (needs a sign-in when viewing is restricted), each node's last Hub receipt time, its online status, and its latest retained sample. |
| `GET /api/nodes/{hostname}/hourly-peaks` | Returns seven days of completed hourly usage summaries and the current partial hour when available. |
| `GET /api/nodes/{hostname}/role-history` | Returns the last hour of distinct Hyper-V, SQL, and SMB observations available for the node. |
| `GET /api/nodes/{hostname}/history` | `range=24h`, `7d` or `30d` and `keys=cpu,mem,disk:C::read,net:<id>:down` (at most 16). Returns `[time, average, peak]` points for each key from the history database, downsampled to about 600 points. `503` when the database is unavailable. |
| `GET /api/ping`, `GET /api/ping/{id}/history` | Network check results (last hour live) and their history; see Network checks. |
| `GET /api/connect`, `GET /api/connect/{id}/history` | New connection check results (last hour live) and their history; see New connections. |
| `GET /api/version` | The Hub's version and the newest published release, used for the "Update available" badge. |
| `GET /api/agent/update`, `GET /api/agent/update/package` | Agents only (`X-Api-Key`, `hostname` query): the update an administrator queued for this computer, with the signed manifest, and its zip. |
| `POST /api/agent/update/problem` | Agents only: the Agent refused that update because of its `signature` or `content`. |
| `GET /api/power` | Power now, and energy and costs per day or month and per computer. `period=7d`, `30d` (default) or `12m`; `hostname` for one computer. `503` when history is off or the database cannot be read. |
| `GET /api/alerts/history` | Finished alerts, newest first, with totals. Optional: `days` (default 30), `source` (`node:<name>` or `check:<name>`), `type`, `expected=false` to leave out expected ones, and `limit` (default 100, at most 5000). `503` when the database cannot be read. |
| `GET /api/stream` | Streams the initial chart history and the active and muted alerts, the pauses and the five newest finished alerts, followed by sample, status, and alert events. |
| `/api/auth/*`, `/api/admin/*` | Sign-in, first-time setup, accounts and machine approval; see below. |
| `GET /` | Serves the dashboard with live charts, an Hourly Peaks tab, role charts, alerts, and collector diagnostics. |

### Sign-in and accounts

The first visit to the dashboard shows **Set up sign-in**. Creating the first administrator needs the one-time setup code the Hub writes to `data\setup-code.txt` (readable only by Administrators of the Hub computer; the Hub wizard can show it), so nobody else on the network can claim the Hub first. Administrators can approve, rename and remove computers, add accounts and choose who can view. A new Hub shows nothing without a sign-in; clear **Manage > Settings > Require a sign-in to view the dashboard** to open viewing to everyone on the network. A Hub that already has accounts keeps its choice after an update, and Manage shows administrators a notice while viewing is open. A Hub that never had an administrator has no saved choice, so it also asks for one. Viewer accounts only see dashboards. Passwords are stored as salted PBKDF2 hashes in `data\users.json`, sign-in is rate-limited (5 failures in 5 minutes lock the address and the account for a while), sessions last 8 hours and every change request needs the `X-ServerPulse-Request` header. Agents keep using the API key. If the administrator password is lost, run `ServerPulse.Hub.exe reset-admin` in an elevated console on the Hub computer, restart the service and use the new setup code.

### Change the shared key

Do this when the key or an install code may have leaked. Up to 3.5.0 the Hub setup wrote the install code to `C:\ProgramData\ServerPulse\setup-Hub.log`, which every Windows user of the Hub computer could read. Later setups remove it from that log, but cannot tell whether someone already read it.

**Every Agent needs the new install code afterwards.** Until then it shows as offline and cannot update from the Hub. Keys under `Hub:NodeKeys` are not changed by these steps, but the install code never contained them.

1. On the Hub computer, run this in an elevated Windows PowerShell. It saves a new random key without showing it and restarts the Hub:

   ```powershell
   $file = "$env:ProgramFiles\ServerPulse\Hub\appsettings.json"
   $settings = Get-Content -Raw -LiteralPath $file | ConvertFrom-Json
   $bytes = [byte[]]::new(24); [Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
   $settings.Hub.ApiKey = [Convert]::ToBase64String($bytes).Replace('+', 'A').Replace('/', 'B')
   $settings | ConvertTo-Json -Depth 10 | Set-Content -Encoding UTF8 -LiteralPath $file
   Restart-Service ServerPulse.Hub
   ```

   If you set the key with a `Hub__ApiKey` variable instead, change it there.
2. In the dashboard, open **Manage > Computers** and click **Copy install code**.
3. On every monitored computer, run the Agent setup, tick **Connect to a different Hub** and paste the new code.
4. Check that every computer is online again.

### Updates from the Hub

Once a day the Hub asks GitHub for the newest published release of `Hub:Updates:Repository` (default this project; turn the check off with `Hub:Updates:Enabled=false`). **Manage > Updates** shows the result and **Check now** repeats it; each computer under Manage > Computers gets an **Update** button, or use **Update all computers**. The Hub checks the signature of the release (see below), downloads the Agent package once, compares it with the signed manifest and serves it only to the queued Agent over the pinned HTTPS connection. The Agent downloads it into a new folder in `C:\ProgramData` that only SYSTEM and Administrators can open, checks the signature and the package itself, replaces only `ServerPulse.Agent.exe`, restarts its service and restores the previous program if the new one does not keep running for 25 seconds; the outcome is written to `C:\ProgramData\ServerPulse\update.log`. The Agent needs to run as LocalSystem (the default) to restart itself. **The Hub updates itself the same way, with one difference:** the Hub service account (NetworkService by default) cannot replace its own files or restart its own service, so the Hub setup registers a small scheduled task, "ServerPulse Hub Updater", that runs as SYSTEM every minute and does nothing unless the Hub left a request in `data\updates`. **Update the Hub to ...** in Manage > Updates makes the Hub download its package, check it against the signed manifest and leave that request; the task only reads there. It copies the package into a folder only SYSTEM and Administrators can open, checks the signature and that copy with its own keys, stops the service, replaces only `ServerPulse.Hub.exe` (never settings, data or scripts; scripts change only through the setup wizard), starts it and puts the old file back if the service does not stay running. The outcome appears on the Updates tab and in `C:\ProgramData\ServerPulse\update.log`. **Run the Hub setup once when you come from 3.5.0 or older:** an update from the dashboard replaces only the program, so the old updater, which trusted files the Hub account can change, would stay. Manage > Updates says so and offers no Hub update until then. Update the Hub before the Agents whenever the schema version changes (3.0.x releases keep it). Computers older than the Hub get an "Update available" badge.

#### Signed releases

Every release from 3.6 on carries `manifest.json`, which lists the version and the name, size and SHA-256 of each file, and `manifest.json.sig`, its signature. The signing key is not on GitHub. The public keys are part of the Hub, the Agent and the Hub updater, and each of them checks for itself:

- The Hub offers a release only when the signature is valid and the manifest is for that version.
- The Agent does not trust the Hub. It checks the signature, that the manifest is for an Agent package of a newer version, and that the package matches. If not, it installs nothing, writes a warning to the Windows Application log and tells the Hub, which shows it in Manage.
- The Hub updater task uses the keys in `Apply-HubUpdate.ps1` in the install folder, which the Hub account cannot change.

So somebody who controls the GitHub account or the Hub can no longer install their own program on your computers this way. A signature does not help against a leaked signing key, and a setup wizard you download and start yourself is not checked.

**Coming from 3.5.0 or older:** those versions do not check signatures, so the step to 3.6 is still made the old way. Install the Hub with its setup wizard first, then update the Agents. From then on everything is checked. An Agent from 3.6 on refuses updates from a Hub before 3.6, because that Hub cannot pass on the signature.

#### Turn off updates from the Hub on one computer

Clear **Let the Hub update the Agent on this computer** in the Agent setup, or run `Install-ServerPulse.ps1 -Component Agent ... -RemoteUpdates Block`. This sets `Agent:AllowRemoteUpdates` to `false` in that computer's `appsettings.json`; the Agent then never asks the Hub for updates, and the Hub cannot change it. The default is `true`, also when an older settings file does not have the entry. Update such a computer with the Agent setup. If you queue an update for it anyway, Manage says after five minutes that the computer has not asked for it.

### Network checks

**Manage > Network checks** lists addresses the Hub pings every 30 seconds (three pings each): your router, a NAS, a public resolver. The overview shows up or down, latency and loss with a chart for the selected range, and the Hub keeps the history in `data\serverpulse.db`. A target that fails three checks in a row raises one alert (dashboard, Discord if configured, and the Windows Application log) and one when it answers again. Targets are limited to your own network (10.x, 172.16-31.x, 192.168.x), Tailscale (100.64-127.x), IPv6 unique-local addresses and the resolvers 1.1.1.1, 1.0.0.1, 8.8.8.8, 8.8.4.4, 9.9.9.9 and 149.112.112.112, so the Hub cannot be used to probe the internet; `Hub:Ping:AllowAnyAddress=true` lifts that (loopback stays blocked). Host names are looked up again on every check. Change the interval with `Hub:Ping:IntervalSeconds` or turn the feature off with `Hub:Ping:Enabled=false`.

### New connections

A ping can keep working through an existing router (NAT) session while new connections fail. The Hub therefore also opens a new TCP connection to `1.1.1.1:443` and `8.8.8.8:443` every 15 seconds, with a new socket and source port each time, and closes it right away. Nothing is sent over it. The overview shows the connect time and the failures with their reason: timed out, refused, network unreachable, no free port or buffer on the Hub computer (Windows errors 10048 and 10055), or other. Windows repeats an unanswered first packet after about one second, so a connect time above one second usually means a lost packet. The check runs on the Hub, so it sees the Hub computer's ports and connection, not those of the other computers.

Edit the targets under **Manage > Network checks** (at most 10, saved in `data\connect-targets.json`). They need an IP address and a port, so DNS cannot affect the result; the same addresses are allowed as for pings, including `Hub:Ping:AllowAnyAddress`.

A target raises one alert when 3 of its last 10 attempts fail, and the alert ends after 10 successes in a row. The alert says what the drop looks like, judged with the pings from the same time:

| Seen | Likely cause |
|---|---|
| The Hub had no free port or buffer | Problem on the Hub computer |
| The router does not answer pings | Local network |
| The router answers; internet pings and new connections fail | Internet line down |
| Pings work; new connections to every target fail | New connections failing |
| Other targets connect | Probably this target |

This needs ping checks for your router (the Hub's default gateway) and at least one internet address; otherwise the cause can stay unclear. The cause can become clearer while the alert is active, which changes the dashboard but sends no second notification.

**Occasional drops** have an alert of their own, because failures that are far apart never reach 3 of 10. It covers all internet targets together and starts when at least 3 % of the attempts of the last 30 minutes failed or took 0.9 seconds or longer, in at least 5 different minutes. It ends after 30 minutes without a failed or slow connection. An outage that already has the alert above does not count as occasional drops too. The overview shows the failed and slow connections of the last 30 minutes for each target, and the alert history keeps when it started and how long it lasted, for example for your provider. The likely cause compares the drops with the pings of the same time:

| Seen | Likely cause |
|---|---|
| The Hub had no free port or buffer | Problem on the Hub computer |
| 1 % or more of the pings to the router are lost | Local network |
| Only one of the targets has drops | Probably this target |
| 1 % or more of the pings to every internet address are lost | Internet line |
| Hardly any ping is lost | Only new connections: the router or the provider may be short of sessions or ports |

Settings under `Hub:Connect`: `IntervalSeconds` (15), `TimeoutSeconds` (3), `WindowAttempts` (10), `RaiseFailures` (3), `ClearSuccesses` (10), `OccasionalPercent` (3; 0 turns the alert for occasional drops off), `OccasionalMinutes` (30; 10 to 60), `SlowMilliseconds` (900) and `Enabled` (true).

### Temperatures

GPU temperature, power, fan and clock are read through LibreHardwareMonitor and need no driver. Drive temperature, wear and hours come from Windows reliability counters; NVMe drives are also asked directly, because Windows often leaves their wear and hours empty. SSDs in USB enclosures usually report no wear. **CPU temperature needs the PawnIO driver** (Windows does not include it) and the Agent service must run as LocalSystem (the default) or elevated. The Agent wizard offers to install it from the official PawnIO releases (version 2.2.0, checked against a pinned SHA-256 and signature); you can also install it yourself (`winget install namazso.PawnIO`) and restart the Agent service. A restart of Windows is sometimes required. Turn the whole sensor reader off with `Agent:EnableHardwareSensors=false`. `ServerPulse.Agent.exe --probe` run as an administrator prints what it can read.

### Power use

The overview shows the power your computers use now, and the energy of today and the last 30 days. **Open power use** charts 7 days, 30 days or 12 months for all computers or one.

- **Processor:** the energy meter of Windows (the `Energy Meter` performance counters), without a driver. Not every computer has one, and virtual machines usually have none. Check a computer with `ServerPulse.Agent.exe --probe`, or with `typeperf "\Energy Meter(*)\Power" -sc 2` in a terminal.
- **Graphics card:** the reading of the card. Graphics built into the processor are not counted again when the processor has a reading.
- **Rest of the computer:** fans, drives, motherboard and memory have no meter. Enter an estimate in watts per computer under **Manage > Power**; it is added for the time the computer reported, including past days. Monitors, routers and losses in the power supply are not measured. Only a meter at the wall socket shows the exact total.

Under **Manage > Power** an administrator sets the price per kWh and the currency, and a different price for a computer in another place or on another plan. The first price also applies to the days recorded so far. A later change counts from that day on, unless **Use these prices for past days too** is ticked. Basic fees and prices that change with the time of day are not included. All prices use the same currency.

Energy is added up per computer and day in `data\serverpulse.db` and kept for five years (`Hub:History:PowerDays`, 31 to 7300). Time without reports is not counted. With `Hub:History:Enabled=false` there is no power page. The settings are in `data\power.json`. Agents before 3.9.0 send graphics card power only.

### Hub port and Tailscale

The Hub wizard asks for the HTTPS port (default 7043; `Hub:Tls:Port`, or `-HubPort` for the script) and offers a Windows Firewall rule for Tailscale (`-AllowTailscale`, 100.64.0.0/10, all profiles) next to the usual local-subnet rule, so the dashboard also opens at `https://<tailscale address>:<port>/` from a phone. After changing the port, give every Agent the new install code (**Manage > Computers > Copy install code**) (rerun its wizard with **Connect to a different Hub**).

### Chart history

The Hub writes one-minute averages and peaks (7 days) and ten-minute averages and peaks (30 days) to `data\serverpulse.db`, next to the other files in `Hub:DataPath`. The range picker on a computer's detail view (1 h, 24 h, 7 d, 30 d) uses it; 1 h is live. The database is created on first start, rolls itself up and prunes itself, and stays small: roughly 20 MB per computer for a month with a few drives and adapters. Change the retention with `Hub:History:MinuteDays` (default 7) and `Hub:History:TenMinuteDays` (default 30), or turn it off with `Hub:History:Enabled=false`. History starts when you update to 2.3, so the long ranges are short at first. Back up or delete the file freely; deleting it only loses history.

By default the Hub marks a node offline once its last accepted push is older than 15 seconds, and raises an offline alert after 2 minutes (`OfflineAlertAfterSeconds`). Nodes awaiting a first sample also get a 60-second startup grace. For a PC that is switched off on purpose, clear **Manage > Computers > Alert me when this computer goes offline**. High CPU alerts require 60 seconds above 85% and clear after 30 seconds at or below 80%. High memory alerts require 60 seconds above 90% and clear after 30 seconds at or below 85%. Drive alerts open above 85% and clear at or below 80%. Service alerts open after two consecutive stopped readings and clear when the service reports running. Drive and service alerts also clear when a later sample no longer lists that drive or service. A physical drive raises an alert at once when it reports Warning or Unhealthy, or has used 90% of its write life (`DriveWearPercent`). Temperature alerts need 10 minutes above 70 °C for an SSD or NVMe drive, or 55 °C for any other drive (including one that does not report its type), and 5 minutes above 90 °C for a CPU or GPU; they clear 1 minute after the reading is 5 degrees lower. A missing reading neither raises nor clears an alert, and Windows does not report a temperature for every drive or GPU. The Hub writes alert and recovery transitions to its Windows Application log.

Active alerts are listed above the computers on the overview, and finished ones under **Alert history**. The Hub keeps active alerts, mutes and pauses in `data\alerts.json`, so a restart neither forgets an alert nor reports it twice. An administrator can mute an alert for 1 day, 7 days or until it clears; a muted alert sends no notifications, and a timed mute that ends while the problem is still there reports it again.

Finished alerts stay in `data\serverpulse.db` for a year (`Hub:History:AlertDays`, 1 to 3650), even with `Hub:History:Enabled=false`. **Open full history** on the overview filters them by computer or network check, type and period, and adds up how often and how long each one had problems. An administrator can add a note to an entry, mark it as expected, which leaves it out of the totals, or remove it.

Before planned work such as a router restart, an administrator can choose **Pause alerts** on the overview: 30 minutes, 1 hour or 2 hours, for the network checks, one computer or everything. Checks and charts go on, but nothing is sent, and alerts that begin and end in that time are recorded as expected. A problem that is still there when the pause ends is reported as usual.

Change these values under `Hub:Alerts` in the Hub settings (see the shipped `appsettings.json`), or with variables such as `Hub__Alerts__Cpu__RaisePercent`. The Hub refuses to start unless each `ClearPercent` is below its `RaisePercent` and `RaisePercent` is below 100. Each Agent's `SampleIntervalSeconds` must stay below `OfflineAfterSeconds`, or healthy nodes will flap offline. The dashboard highlights a CPU, memory or drive reading above the matching `RaisePercent`. The Hourly Peaks "Above CPU threshold" column counts time above the CPU `RaisePercent` that was in force when each hour was recorded, so changing the setting does not rewrite saved hours. Hours saved by earlier versions count as 85%.

Hourly averages and time above threshold are estimates across consecutive readings. Observation gaps are excluded. Reported thermal throttling counts Windows thermal-zone signals and treats electrical limiting separately. Drive capacity and I/O use local fixed drive letters.

## License

ServerPulse is released under the [MIT License](LICENSE). The bundled Chart.js files keep their own licenses in `src/ServerPulse.Hub/wwwroot`.
