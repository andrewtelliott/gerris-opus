# G-011 — Dependency selection and feasibility gate

Gate held 2026-12-14 on macOS 27.2.1 / Apple M3 Max, reviewing evidence from G-001–G-010. Validation required: review measurements and licenses, identify failed targets and blockers, and stop affected implementation until a viable approach exists.

## 1. Selected dependencies

| Area | Choice | Version | License (nuspec / repo) | Evidence | Notes |
|---|---|---|---|---|---|
| Runtime | .NET | SDK 10.0.405 / runtime 10.0.16 (LTS) | MIT | G-001 | Repo-local (`./.dotnet`) |
| Desktop UI | Avalonia (+Desktop, Native, Skia, HarfBuzz, Themes.Fluent) | 12.2.1 | MIT | G-004 | **NativeAOT is required** for the empty-memory budget. `Avalonia.BuildServices` (build telemetry, MIT) arrives transitively; builds set `AVALONIA_TELEMETRY_OPTOUT=1` |
| Rendering | SkiaSharp 3.119.4, HarfBuzzSharp 8.3.1.3 | — | MIT | G-004 | Pulled in by Avalonia |
| Editor control | Avalonia.AvaloniaEdit | 12.0.0 | MIT | G-005 | Used as a **mirror** of the core buffer, not as storage |
| UI tests | Avalonia.Headless | 12.2.1 | MIT | G-005 | `HeadlessUnitTestSession` works under MSTest |
| Syntax | TreeSitter.DotNet (core 0.26 + bundled grammars) | 1.3.0 | MIT (bindings, core, every grammar used) | G-006 | Ship only the grammars Gerris uses (the full osx-arm64 set is 63 MB). Gerris writes its own highlight queries |
| Fallback coloring (G-110) | AvaloniaEdit.TextMate → TextMateSharp + TextMateSharp.Grammars | 12.0.0 → 2.0.3 | MIT | nuspec check 2026-12-14 | Covers languages with no bundled grammar. Native/regex dependencies get re-checked at G-110 |
| MCP | ModelContextProtocol, .Core, .AspNetCore (official C# SDK) | 2.4.1 | **Apache-2.0** | G-010 | STDIO and Streamable HTTP proven against one live buffer |
| Tests | MSTest | 4.5.3 | MIT | G-002 | VSTest runner through `dotnet test` |
| Benchmarks | BenchmarkDotNet | 0.15.8 | MIT | G-005 | Plus the external harness `bench/Gerris.Bench` |
| Git | System `git` CLI (2.44.0 here), invoked as a process | — | GPL-2.0 (not linked) | G-001 | Missing git gets reported explicitly (G-224) |
| LSP/DAP/JSON-RPC | Built in Gerris (framing, correlation, cancellation) | — | — | — | No reflection-heavy RPC library, so the code stays AOT-compatible |

## 2. Measurements against budgets (macOS ARM64)

| Budget | Measured | Status |
|---|---|---|
| Empty desktop ≤ 100 MB | NativeAOT 77.1 MiB; JIT 121.7 MiB; R2R 119.2 MiB (G-004) | **Met only with NativeAOT.** JIT/R2R fail |
| Cold start ≤ 1 s | Warm-cache median 203 ms (AOT); first launch of a fresh binary 1,051–1,100 ms | Warm: met. **First launch after build: failed** (cold file cache) and stays recorded, not relaxed. Re-measured in G-302 |
| Idle CPU ≤ 0.5 % | 0.055–0.090 % (G-004) | Met for the empty window |
| Input-to-present p95 ≤ 8 ms | Storage cost per keystroke ≤ 2.2 µs; headless edit+render p95 8.28 ms (1 MiB) and 15.62 ms (10 MiB) in Skia raster (G-005) | **Unproven.** Headless raster isn't presentation; measured in G-303 |
| 120 FPS | Headless scroll+render median 7.4–8.6 ms, p95 10.2–11.5 ms (raster) | **Unproven / at risk.** On-screen Metal measurement is G-304 |
| 100 MB file with graceful degradation | Core piece tree 222.5 MiB; AvaloniaEdit 751.8 MiB more, with edit+render p95 418 ms (G-005) | **AvaloniaEdit fails here.** Large-file mode needs its own view (below) |
| 100k-file workspace without eager loading | Fixture exists (G-002) | Unproven: G-050/G-306 |
| Transient start-up peak (not a stated budget) | 403–448 MiB with Metal/OpenGL; 86 MiB with software rendering (G-004) | **Open risk**, tracked in G-300 |

## 3. Viable approaches established (implementation proceeds)

1. **Text core**: the persistent piece tree (G-005 prototype) becomes `Gerris.Core` text storage (G-030). It's the single authoritative buffer. Snapshots are immutable roots, readable from any thread.
2. **Desktop editor**: AvaloniaEdit `TextDocument` mirrors the core buffer. It's created once on open and updated by O(edit) replay of committed edit batches on the UI thread. Editor input goes to the core first (version-checked).
3. **Large-file mode**: above a size/line threshold (set in G-035), the desktop draws the viewport straight from core snapshots without AvaloniaEdit. Syntax and LSP are off for those files.
4. **Desktop build**: published with NativeAOT (compiled bindings, System.Text.Json source generation, no runtime reflection). JIT builds are allowed for development and tests only.
5. **Syntax**: Tree-sitter for C#, Razor, HTML, CSS, JS/JSX, TS/TSX, JSON, Python and Bash. TextMate fallback for SCSS/Sass/Less, Vue, SQL, XML/XSLT, YAML, Markdown, PowerShell, Dockerfile, TOML/INI/env and MSBuild.
6. **Protocol clients**: Gerris's own JSON-RPC (LSP) and DAP clients, tested against deterministic fake servers and adapters in-repo (allowed by the contract: "deterministic fakes for … protocol boundaries").
7. **MCP**: official SDK 2.4.1. Shared services hold the behavior, and MCP tool classes are thin adapters grouped by area (not one class per tool).

## 4. Blockers and the implementation they stop

Implementation stops for every task whose validation needs a blocked provider or platform. When such a task comes up it's marked `[!]` with a reference to the blocker below. Provider-agnostic parts shared with unblocked tasks still get built and tested with fakes. Nothing is simulated to claim a real-provider result.

| ID | Blocker | Who resolves it | Tasks stopped (fully or for the named part) |
|---|---|---|---|
| B1 | No standalone C#/Razor language server (Roslyn LSP download declined; `csharp-ls` has no Razor support) | User approval (G-007) | G-007, G-131, G-132, G-134, G-135, G-136; C#/Razor parts of G-311–G-315, G-319 |
| B2 | No .NET debug adapter (netcoredbg download declined; vsdbg license-restricted) | User approval (G-008) | G-008, G-188, G-189, G-222; debug parts of G-311–G-315, G-319, G-320 |
| B3 | No js-debug / browser / Blazor WASM debugging stack (download declined) | User approval (G-009) | G-009, G-190, G-191, G-192; G-315 (WASM), G-316, G-317 |
| B4 | VS Code baseline not approved | User approval (G-003) | G-003; the VS Code comparison rows of G-300–G-310 (Gerris's absolute budgets are still measured) |
| B5 | No Windows x64/ARM64 machine; CI declined | User (machine or CI approval) | Windows halves of every "both platforms / each OS" validation; G-198 run; G-295, G-296; Windows parts of G-297–G-299 |
| B6 | npm language servers and Python venv declined (HTML/CSS/JSON/YAML/TypeScript/Vue/Angular/Bash/Dockerfile servers, Pyright, debugpy) | User approval | G-137–G-145, G-148, G-149, completion part of G-152, G-154, G-193, G-316–G-318 |
| B7 | PowerShell (`pwsh`) not installed | User approval to install a repo-local runtime | G-151, G-194, PowerShell part of G-318 |
| B8 | No XML language server available (none installed or requested) | User approval | Schema-completion part of G-147 |

**Release gates.** The backlog makes Razor/Blazor support and debugger feasibility release gates. Both are **unmet** (B1–B3). V1 completion can't be claimed until they're resolved (see G-326).

## 5. Gate decision

- **Proceed**: G-012 onward for the core, workspace, editor, syntax (Tree-sitter + TextMate), generic LSP/DAP machinery against fakes, terminal (macOS PTY), build/run/test/Git tools, MCP, headless, macOS packaging and benchmarks.
- **Stopped until unblocked**: the tasks in section 4. Each is recorded, not faked.
- **Open risks**, with the tasks that measure them: first-launch cold start (G-302), GPU start-up peak (G-300), on-screen latency and frame rate (G-303/G-304), large-file mode memory (G-305).
