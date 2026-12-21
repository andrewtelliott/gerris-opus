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

## Why file-name search costs more than content search (warm cache)

`WorkspaceScaleProbe` now times the walk alone and the match alone on the 100k tree (`artifacts/bench/g306-split.json`, two runs):

| step | ms (run 1 / run 2) |
|---|---|
| walk only: `WorkspaceWalker.Files` enumerates all 100k files | 580 / 763 |
| match only over an in-memory list of the same names ('file') | 6 / 6.4 |
| file-name search 'file' (`FindFiles`, max 200) | 441 / 427 |
| content search 'class' (page of 200 files) | 220 / 225 |

Cause: `FindFiles` walks the whole workspace on every call. It never stops early, because it has to count every match for the truncation flag. The walk is the cost, not the matching. The content search stops after one page of 200 files, so it does less walking.

The 1565 ms first-run figure above was cold filesystem cache. The warm figure is about 430 ms.

Per-keystroke target: under 100 ms. Matching over a cached list is about 6 ms, so the fix is a per-workspace cached file index, rebuilt on watcher change. That is a design change in Core and is not made in this commit. Decision needed from Main.
