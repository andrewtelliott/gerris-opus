# G-308 memory recovery after repeated workspace cycles (engine probe, not official)

Probe: `Gerris.Benchmarks cycles <file> <n>` (`bench/Gerris.Benchmarks/WorkspaceCycleProbe.cs`).
One cycle: open the root, open one document, apply one edit in memory, list the root, run a small content search,
close the document with `Discard`, drop the objects, `GC.Collect` twice, then sample physical footprint.
The file is a 4-line C# sample (`artifacts/bench/g308/ws/sample.cs`). Edits never reach disk.

## Results

| run | cycles | first MiB | last MiB | min MiB | max MiB | open docs after close | retained snapshots after close |
|---|---:|---:|---:|---:|---:|---:|---:|
| 1 | 30 | 30.8 | 33.7 | 30.8 | 33.7 | 0 | 0 |
| 2 | 150 | 30.8 | 34.8 | 30.8 | 34.8 | 0 | 0 |

Footprint by cycle (run 2, one value per 0.1 MiB step): flat near 31.9 MiB for cycles 3–9, rising in steps to
34.8 MiB by about cycle 110 and flat over the last five cycles.

## Reading

- No document leak and no snapshot leak: every cycle ends with zero open documents and zero retained snapshots.
- Not a plateau: footprint rose by about 4 MiB in steps over 150 cycles. The cause is not identified. Likely
  candidates (allocator growth, tiered JIT code, caches inside the engine) were not tested, so this is not a leak
  finding either. A longer run (1000+ cycles) and a heap diff are needed before calling it a leak.
- Provider and process disposal (MCP providers, language servers, watchers) is NOT covered: this probe runs engine
  objects only, with no providers or UI. The G-308 validation requires it; it is open.
- Single process, `GC.Collect` before each sample (the sample is after collection, so it excludes garbage).
  Not an official run; load not controlled.
