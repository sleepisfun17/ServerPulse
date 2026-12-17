# Roadmap

Start here when picking up work.

## Waiting for a person

- Push `v2.0.0` and confirm the Release and CI workflows run, the draft release has both zips, and the Hub zip installs on a test machine.
- Open the dashboard in light and dark at phone and desktop width. Check node card selection, badges, chart colors, the header toggle and the taller selects.
- Send a real alert to a Discord webhook and a recovery message.
- Run the Agent with each role enabled (Hyper-V, SQL, file server, thermal) on the matching machine.
- Point the README download instructions at the GitHub Releases page once a release exists.

## Open work

- `NodeStore` holds one lock while subscribing (copies up to 3,601 points per node) and each SSE client serializes every event separately. Fine for a few nodes; revisit before scaling.
- One shared API key authenticates all Agents and the hostname comes from the payload, so any key holder can impersonate any roster node. Per-node keys would close this.
- Read endpoints are unauthenticated and `/api/stream` allows 32 clients with no per-address limit.
- The dashboard's 85% highlight and the hourly "above 85%" figure are fixed and do not follow `Hub:Alerts`.
- P/Invoke uses `DllImport` and raw `IntPtr` counter handles; migrate to `LibraryImport` only if AOT or trimming becomes a goal.

## Known limits

- Windows-only; Agents and the Hub are unsigned self-contained win-x64 executables.
- Detailed samples are kept in memory for one hour and are lost on Hub restart; only hourly summaries persist (seven days).
