# G-300 footprint matrix: what sits in the empty-window memory

Measured 2026-12-21 on macOS 27.x, Apple M3 Max, osx-arm64. Engine excluded (empty folder `empty2`).
Method: `footprint -p <pid>` 35 s after launch, 3 fresh launches per configuration. The table gives the
steady value (`Footprint`, MB) and the lifetime peak (`phys_footprint_peak`, MB). Each cell is the
median of three; the raw values are in `/tmp/gerris-mem/matrix.tsv` (not committed).

Machine load was about 116 on 14 cores during the run. Memory is not distorted by CPU load, so the
values are comparable; frame time and CPU were not measured here.

## Results

| Configuration | Steady MB (median, runs) | Peak MB (median) | Change vs default steady |
|---|---:|---:|---:|
| **Product, NativeAOT, default** (Metal, 1200×800, Fluent, GC defaults) | **91** (91, 91, 91) | 417 | — |
| Product, NativeAOT, software renderer | 95 (95, 95, 76) | 95 | +4, peak -322 |
| Product, NativeAOT, OpenGL renderer | 88 | 415 | -3 |
| Product, NativeAOT, Skia GPU cache cap 32 MB | 87 | 414 | -4 |
| Product, NativeAOT, window 800×600 | 64 | 389 | -27 |
| Product, NativeAOT, window 1400×900 | 102 | 430 | +11 |
| Product, NativeAOT, `DOTNET_GCConserveMemory=5` | 87 | 414 | -4 |
| Product, NativeAOT, `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1` | 87 | 414 | -4 |
| Product, NativeAOT, bottom panels not built (SEARCH, GIT, TERMINAL) | 84 | 411 | -7 |
| Product, NativeAOT, no syntax highlighting | 87 | 414 | -4 |
| Product, NativeAOT, no bottom panels and no highlighting | 85 | 411 | -6 |
| Product, JIT (`bin/Release`, framework-dependent), default | 144 (one run at 35 s) | 470 | +53 |
| Floor: G-004 prototype, NativeAOT, Metal, Fluent, empty `TextBlock` | 78 (78, 78, 79) | 404 | — |
| Floor: prototype, NativeAOT, software renderer | 69 (69, 68, 84) | 84 | -9 |
| Floor: prototype, NativeAOT, Simple theme | 77 (77, 77, 78) | 404 | -1 |

Notes:
- The "Product, NativeAOT, default" row has one duplicate launch: the first run of this configuration was
  overlapped by a second runner for about a minute. Its two readings (91/414 and 91/418) agree, so the
  median is unchanged. The other two launches are clean.
- The prototype has `InvariantGlobalization=true` (see `prototypes/Gerris.Proto.Desktop/Gerris.Proto.Desktop.csproj`), the product has it false.
- The product AOT build needed `-p:IlcTreatWarningsAsErrors=false` (see the blocker below). That is a
  measurement switch only and is not in the product.

## Reading the numbers

**Floor and what sits on top.** The framework floor for an empty Avalonia window on this machine is
78 MB steady (G-004 measured 77 MB). Our window adds about 13 MB on top, in the default product
(91 MB). Of that, the bottom panels account for about 7 MB and syntax highlighting for about 4 MB; the
rest (shell, tree, engine startup, Avalonia controls) is about 2 MB. Removing both bottom panels and
highlighting reaches 85 MB, not the 78 MB floor, so the rest of the difference is in parts not varied
here.

**Under 100 MB.** The default NativeAOT product is already at 91 MB steady, which is under the 100 MB
budget (and under 95.4 MiB, the strict reading in G-004). The JIT build of the same code is 144 MB, so
the publish mode is the largest single factor. The budget is therefore reached by publishing with
NativeAOT, and the configuration tweaks only add margin.

**The start-up spike.** Metal and OpenGL both peak at about 415 MB. The software renderer removes the
spike (peak 84 to 95 MB) but was not timed for frame rate or text quality; those costs are unmeasured
here. GPU cache cap and GC conserve make no difference to the peak.

## Costs (not measured here)

- Software renderer: no GPU rasterisation. Expect higher CPU per frame and possibly different text
  rendering. Frame time and text sharpness were NOT measured.
- Window 800×600: -27 MB, but a smaller default window is a visible change, not a configuration win.
- GC conserve memory: may cost collection time. Not timed.
- Invariant globalization: -4 MB, but it changes culture, number formatting and text collation. Not recommended without a separate review.

## Configuration change decision

No configuration-only change wins clearly without visible loss. The candidates (software renderer, GC
conserve, invariant globalization, cache cap) either cost frame time or text quality, which were not
measured, or save only about 4 MB. Nothing is committed for the configuration. The decision to
publish NativeAOT is the one that matters, and it is blocked by the next point.

## Blocker: NativeAOT publish of the product

`./scripts/dotnet publish src/Gerris.Desktop -c Release -r osx-arm64 -p:PublishAot=true` fails in
2 of 4 attempts on this tree. The failure is `IL3053` and `IL2104` from the `TreeSitter` 1.3.0 package
(`TreeSitter.dll`, `netstandard2.0`), which are AOT and trim analysis warnings. `Directory.Build.props`
sets `TreatWarningsAsErrors=true`, so they become errors. With `-p:IlcTreatWarningsAsErrors=false`
the build succeeds (the warnings remain). This needs an owner decision: either the TreeSitter usage
is made AOT-safe or the warnings are suppressed for that assembly. It is outside this slice.

## Platform checks not run

- Windows: not run.
- JIT: one reading at 35 s only (the earlier baseline), not three.
