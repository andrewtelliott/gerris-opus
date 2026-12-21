# G-309 simultaneous agent and human editing (engine probe, first pass, not official)

Probe: `Gerris.Benchmarks concurrent <file> <readers> <edits>` (`bench/Gerris.Benchmarks/ConcurrencyProbe.cs`).
One writer applies single-character edits to one open document through `Document.ApplyEdits`. Every 10th edit uses
the version from before the last successful edit, so it must fail with `stale_version`. Reader threads run
`WorkspaceSearch.SearchPage` (query `class`, 50 files) on the same directory. The writer starts only after every
reader has completed a query. Raw output: `artifacts/bench/g309-probe.json`.

## Result (4 readers, 5000 edits, 4-line sample file)

| pass | edits | stale edits | stale rejected | unexpected | length grew by exact successes | reader queries | edit p50 ms | edit p95 ms |
|---|---:|---:|---:|---:|---|---:|---:|---:|
| without readers | 4500 | 500 | 500 | 0 | yes | 0 | 0.003 | 0.005 |
| with 4 readers | 4500 | 500 | 500 | 0 | yes | 19 | 0.003 | 0.004 |

## Reading

- Version conflicts: correct. All 1000 stale-version edits were rejected with `stale_version`, none applied, and the
  document length matched the successful-edit count exactly.
- Latency under contention is NOT measured. The whole edit pass takes a few milliseconds, and the readers completed
  only 19 queries inside it. The "with readers" row therefore does not measure contention. A valid run needs a
  writer loop lasting several seconds on a larger file, with reader load sustained throughout.
- Not covered: MCP transport and the MCP server, the UI edit path (keystrokes, Avalonia dispatch), and real
  multi-process access. This probe is in-process engine only.
- Not an official run; load not controlled.

Open for G-309: rerun with a sustained writer window (for example 10 s, or a 100 MiB file), and an MCP or UI driver.
