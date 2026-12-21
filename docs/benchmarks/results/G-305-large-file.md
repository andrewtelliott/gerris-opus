# G-305 100 MiB file (scaled, not official)

Fixture: `artifacts/bench/fx/large-100mib.cs`, 100 MiB of one repeated C# line (generated, git-ignored).

## Typing on the large file (`Gerris.Bench typing --file`)

1 run, 50 keystrokes, load 138 on 14 cores, verdict `invalid`.
Per-keystroke latency is the render-thread commit (lower bound, see G-303):
median 13.9 ms, p95 89.5 ms. Open time is not measured by this probe.

## Footprint while typing (single sample, not a bench run)

Same file, app started with `GERRIS_BENCH_INPUT=100000`, `footprint -p` at 30 s, about 2800 keystrokes in:
phys_footprint 1658 MB, phys_footprint_peak 1715 MB.
This is one sample under load, not a steady-state figure. The budget for an active workspace is 200 MB (methodology.md).
It is a product problem: it is reported to Main as a finding.

## Not done

- Graceful disabling of expensive features on large files (the check Main asked for) was not examined.
- Open time, scroll, search, and localized edit timing on the 100 MiB file were not measured.
- No official run. Load was high.
