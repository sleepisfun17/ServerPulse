# CLAUDE.md

ServerPulse monitors Windows machines on a LAN: an Agent service pushes metrics to a Hub that alerts and serves a dashboard. .NET 10, Windows-only. The full guide is [AGENTS.md](AGENTS.md); read it before changing code. Open work is in [docs/ROADMAP.md](docs/ROADMAP.md).

```powershell
dotnet build ServerPulse.slnx
dotnet test ServerPulse.slnx
.\Publish.ps1
```

Hard rules:

- Wire format: add new fields as optional and gate them on a schema version; old Agents must keep working against a new Hub.
- Every `wwwroot` file needs a `MapAsset` line in `Dashboard.cs`.
- Use the source-generated JSON contexts only. Never log the API key or Discord webhook URL.
- Commit `packages.lock.json` changes with any package change. Colors in the dashboard are tokens, never raw hex.
- Never launch the Agent or Hub as a service from an agent session; use consoles for end-to-end checks.
