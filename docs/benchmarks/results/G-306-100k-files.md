# G-306 100k files (one pass, not official)

Fixture: `Gerris.Fixtures generate HundredThousandFileTree artifacts/bench/fx/tree100k` (100000 files, 1112 dirs, 8.9 MB,
generated in 14.6 s). Probe: `Gerris.Benchmarks workspace <dir>` (`bench/Gerris.Benchmarks/WorkspaceScaleProbe.cs`). Raw output: `artifacts/bench/g306-probe.json`.

| step | wall ms | footprint MiB after |
|---|---:|---:|
| root list page (limit 5000) | 18.9 | 29.7 |
| expand folder `src` (limit 5000) | 77.6 | 29.9 |
| tree first page (depth 3, limit 5000) | 48.5 | 31.1 |
| file-name search `file` (max 200) | 1564.7 | 42.9 |
| content search `class` (page of 200 files) | 802.4 | 46.8 |
| content search, cancel requested at 200 ms | returned 71.3 ms after cancel | 47.5 |

Observations:
- Cancellation returns `OperationResult` with code `cancelled`; it does not throw. The probe records this.
- `PeakWorkingSet64` is 0 on macOS, so no peak figure is reported. Footprint values are single samples after each step.
- Single pass, no warm-up, load not controlled. Not an official run, and the verdict is not set.
- Not measured: the app's own folder tree expand with watching on, and UI time.
