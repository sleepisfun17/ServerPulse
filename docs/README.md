# Documentation

| File | Purpose |
| --- | --- |
| [../README.md](../README.md) | Install, configure and operate ServerPulse |
| [../AGENTS.md](../AGENTS.md) | Architecture, conventions and release steps for coding agents |
| [ROADMAP.md](ROADMAP.md) | Open work and checks waiting for a person |
| [TEST-CHECKLIST.md](TEST-CHECKLIST.md) | Checks for a person: every release, still open, and per part of the program |
| [../CHANGELOG.md](../CHANGELOG.md) | Release history; feeds the GitHub Release notes |

## Feature status

Status is as of 2026-12-17. "Needs human check" means the code and unit tests exist but nobody has verified it on real hardware or a real service.

| Feature | Status |
| --- | --- |
| Agent sampling, Hub ingest, alerts, hourly history | Unit and endpoint tests pass; in use |
| Hyper-V, SQL and SMB role metrics | Needs human check on each role's real machine |
| Thermal zone metrics | Needs human check; platforms may expose no usable counters |
| Discord notifications | Unit tests with a fake HTTP handler only; needs human check against a real webhook |
| Light theme and theme toggle | Needs human check in a browser (not rendered yet) |
| Touch-target sizes, hidden-tab redraw pause | Needs human check in a browser at phone and desktop width |
| Configurable highlight and hourly CPU threshold | Unit tests pass; needs human check in a browser with a changed `Hub:Alerts:Cpu:RaisePercent` |
| Per-node API keys | Endpoint and unit tests pass; needs human check with a real Agent using a node key |
| Dependabot lock-file bot and CI visibility | Needs human check on the next Dependabot PR: the PR should show one green CI check and no red placeholder run |
| Power use and costs | Unit, endpoint and headless Edge tests pass; real readings seen on one Intel PC with an AMD card only. Needs human check on the other computers |
| Signed releases built on the maintainer's computer | In use since 3.6.0 (2026-12-25); a refused release was only seen in Windows Sandbox |
