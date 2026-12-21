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

## Long runs (engine-cycles, 3000 cycles)

Command: `engine-cycles <mode> <file> <dataDir> <n> <every>` (`bench/Gerris.Benchmarks/EngineCycleProbe.cs`). Each cycle opens the workspace (watchers on), opens and edits one document, closes with discard. Checkpoints collect the process before reading managed heap and count how many per-cycle `Workspace`, `Document` and `GerrisEngine` objects are still reachable.

| mode | cycles | footprint MiB (first → last) | managed MiB (first → last) | threads | reachable workspace/document/engine after close |
|---|---|---|---|---|---|
| shared (one engine, data dir) | 250 → 3000 | 56.36 → 56.86 | 2.05 → 2.40 | 16–17 | 1 / 1 / 0 (the latest, still in a local) |
| engine (engine per cycle, dispose) | 250 → 3000 | 58.41 → 52.27 (one drop at ~750) | 2.07 → 2.64 | 15–17 | 1 / 1 / 1 (the latest) |

Earlier 500-cycle runs (every 100): service 54.0 → 54.5 MiB; shared 57.5 → 58.2; engine 58.5 → 60.0. Footprint plateaus after the first few hundred cycles.

Reading:
- Footprint: plateau. No linear growth.
- Reachable objects: no growth. Each cycle's Workspace/Document/Engine is released; only the latest, which the probe holds in a local, is reachable.
- Managed heap: slow linear growth, about 130 B/cycle (shared) and about 210 B/cycle (engine). Small, but not a plateau. The holder is NOT identified: it is not a per-cycle Workspace, Document or Engine. Candidates to check: per-workspace id or path caches, event subscriptions held by a long-lived service, recovery or trust stores. Not fixed in this commit.
- Not covered: LanguageSessions with a FakeProcess lsp: server (needs the test-kit fake process, not referenced from the bench project). Watcher is covered: `service` mode opens with watch on.

## EventStream capacity and the LanguageSessions variant (1500 cycles, checkpoints every 250)

Raw JSON: `artifacts/bench/g308/cap16.json`, `cap4096.json`, `lsp1500.json` (not committed).

| run | footprint MiB (250 → 1500) | managed MB (250 → 1500) | threads | children after close |
|---|---|---|---|---|
| shared, EventCapacity 16 | 56.38 → 57.75 | 1.97 → 2.24 | 16–19 | 0 |
| shared, EventCapacity 4096 (control) | 56.61 → 51.83 | 2.03 → 2.28 | 16–19 | 0 |
| lsp (fake `lsp:` server, completion each cycle) | 61.06 → 61.39 | 2.51 → 2.69 | 22–24 | 0 |

- EventStream hypothesis: not confirmed. Capacity 16 grows at the same managed slope as capacity 4096 (about 225 vs 200 B/cycle over 1250 cycles), so the bounded event buffer is not the holder. The earlier 130 B/cycle figure came from a longer run and is within noise of these slopes.
- LanguageSessions: the fake server was running after each completion (`cyclesServerRunning` = 1500 of 1500), and no child process remained after `CloseWorkspaceAsync` in any cycle (`cyclesWithChildAfterClose` = 0). Footprint is flat after the first 250 cycles.
- Managed growth remains small and linear (about 150–225 B/cycle). Holder not identified.
