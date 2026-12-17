# Roadmap

Start here when picking up work.

## Waiting for a person

- Push `v2.0.0` and confirm the Release and CI workflows run, the draft release has both zips, and the Hub zip installs on a test machine.
- Open the dashboard in light and dark at phone and desktop width. Check node card selection, badges, chart colors, the header toggle and the taller selects.
- Give one Agent its own `Hub:NodeKeys` key and confirm it reports while the shared key is rejected for that node.
- Send a real alert to a Discord webhook and a recovery message.
- Run the Agent with each role enabled (Hyper-V, SQL, file server, thermal) on the matching machine.
- Point the README download instructions at the GitHub Releases page once a release exists.

## Open work

- `NodeStore` lock cost was measured on 2026-12-17 (release build, 20 nodes with a full hour of samples): `Subscribe` holds the lock about 1-2 ms, an ingest about 2 microseconds and `GetNodes` 7 microseconds, so the single lock is not a bottleneck and was left alone. The real cost of an SSE connect is the initial snapshot: about 11.7 MiB of JSON and 50-80 ms CPU per client at 20 nodes (roughly 1.7 MiB and under 10 ms at 3 nodes), serialized outside the lock for each client. If nodes grow well beyond a handful, cache the serialized history for a second or send it in a smaller window before changing the lock.
- Read endpoints are unauthenticated and `/api/stream` allows 32 clients with no per-address limit.
- The dashboard's 85% highlight and the hourly "above 85%" figure are fixed and do not follow `Hub:Alerts`.
- P/Invoke uses `DllImport` and raw `IntPtr` counter handles; migrate to `LibraryImport` only if AOT or trimming becomes a goal.

## Known limits

- Windows-only; Agents and the Hub are unsigned self-contained win-x64 executables.
- Detailed samples are kept in memory for one hour and are lost on Hub restart; only hourly summaries persist (seven days).
