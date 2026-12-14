# G-001 — Repository audit and environment record

Observed 2026-12-14 on the development machine. Every statement below comes from a command run that day, quoted inline.

## Repository state at start

| Item | Finding | Evidence |
|---|---|---|
| Working tree | Empty directory | `ls -la` → only `.` and `..` |
| Version control | None | `git status` → `fatal: not a git repository` |
| Projects / dependencies / tests / docs | None present | Same `ls -la` (no files at all) |
| Friend's original Gerris repository | Not on this machine | `ls -d ~/gerris* ~/*gerris* ~/Gerris*` → only `~/gerris-opus` |

### Reuse decisions

- No code existed, so there's nothing to reuse and every component is new. The contract clause "reuse compliant implementations" applies to libraries and providers; those decisions are recorded in G-011.
- The backlog's suggested project names are adopted unless G-011 or G-012 records a reason to change them.

## Machine and toolchain

| Item | Value | Evidence |
|---|---|---|
| OS | macOS 27.2.1 (build 26B131), Darwin, arm64 | `sw_vers`, `uname -m` |
| CPU / RAM | Apple M3 Max, 14 logical CPUs, 38654705664 bytes RAM | `sysctl machdep.cpu.brand_string hw.ncpu hw.memsize` |
| Display | Built-in Liquid Retina XDR, 3456×2234 Retina | `system_profiler SPDisplaysDataType` |
| System .NET | SDK 3.1.413 + 5.0.401 at `/usr/local/share/dotnet`, Mach-O **x86_64**; running it fails with `Bad CPU type in executable` | `file`, `dotnet --info` |
| Rosetta 2 | **Absent**: `arch -x86_64 /usr/bin/true` → `Bad CPU type`; no `oahd` process | `arch`, `pgrep oahd` |
| Repo-local .NET | SDK 10.0.405 / runtime 10.0.16 / host arm64, RID `osx-arm64`, at `./.dotnet` | `./scripts/dotnet --info` |
| SDK provenance | `dotnet-sdk-10.0.405-osx-arm64.tar.gz`, SHA-512 matched `release-metadata/10.0/releases.json`; `codesign` TeamIdentifier `UBF8T346G9` | install log 2026-12-14 |
| git | 2.44.0 (`/opt/homebrew/bin/git`) | `git --version` |
| Node / npm | v26.0.0 / 12.0.1 (Homebrew); nvm also has v22.22.2, v24.15.0 | `node --version`, `ls ~/.nvm/versions/node` |
| Python | 3.14.7, no `debugpy` module | `python3 --version`, `import debugpy` → ModuleNotFoundError |
| Xcode / clang / cmake | Xcode 27.2 (27B52), Apple clang 21.0.0, cmake 3.29.2 | `xcodebuild -version`, `clang --version`, `cmake --version` |
| Xcode LSP/DAP binaries | `clangd`, `sourcekit-lsp`, `lldb-dap` present | `xcrun --find …` |
| Native debugging authorization | `Developer mode is currently disabled` (attaching lldb would show an authorization prompt) | `DevToolsSecurity -status` |
| VS Code | 1.148.0, universal (x86_64 + arm64) | `Info.plist`, `file` |
| Docker | CLI arm64 present; daemon not running | `docker info` → socket missing |
| Mono | `/Library/Frameworks/Mono.framework` present (not used) | `which mono` |
| Measurement tools | `/usr/bin/footprint`, `vmmap`, `leaks`, `heap` | `which` |
| PowerShell (`pwsh`) | Not installed | `which pwsh` → not found |

## Approvals and environment decisions (user, 2026-12-14)

| Request | Decision |
|---|---|
| Download .NET SDK 10.0.405 osx-arm64 into `./.dotnet` (SHA-512 verified, off PATH, no installer) | **Approved** (done) |
| NuGet packages into `./.nuget/packages` (Avalonia, AvaloniaEdit, MSTest, BenchmarkDotNet, ModelContextProtocol, Tree-sitter bindings) | **Approved** |
| `npm install` language servers into `./.tools/node`; Python venv `./.venv` with debugpy | **Declined** |
| Standalone providers into `./.tools`: netcoredbg 3.2.0 osx-arm64, js-debug-dap v1.151.0, Roslyn C#/Razor language server, Tree-sitter grammar sources | **Declined** |
| VS Code baseline: run installed VS Code with repo-local profile, install C#/web extensions there | **Declined** |
| Windows validation | **Record Windows checks as not run** (no private GitHub repo/CI) |

### What the declined items block (re-checked at the G-011 gate)

- G-003 VS Code baseline: the measurement approach the user declined.
- G-007 standalone C#/Razor language services: the only standalone servers need provider downloads.
- G-008 .NET DAP adapter (netcoredbg): download declined. Also, the Microsoft `vsdbg` license restricts it to Microsoft products, so the backlog rules it out.
- G-009 browser/Node DAP (js-debug) and Blazor WASM debugging: download declined.
- Later tasks whose validation says "actual/real provider" for C#, Razor, web, Python, PowerShell or Bash language servers, or for real debug adapters. G-011 lists them.
- Windows x64/ARM64 checks: every validation that names Windows is recorded as not run.

## Build and test results

- Nothing to build: no projects existed (see repository state).
- Toolchain smoke: `./scripts/dotnet --info` exits 0 and reports SDK 10.0.405, host arm64, RID osx-arm64.

## Sandbox measures (managed device)

`scripts/dotnet` keeps all SDK state inside the repository: `HOME`, `DOTNET_CLI_HOME`, `NUGET_PACKAGES`, `NUGET_HTTP_CACHE_PATH` and `NUGET_PLUGINS_CACHE_PATH` all point under the repo. It also sets `DOTNET_CLI_TELEMETRY_OPTOUT=1`, `DOTNET_GENERATE_ASPNET_CERTIFICATE=false` (no dev-certificate keychain writes), `DOTNET_ADD_GLOBAL_TOOLS_TO_PATH=false`, `AVALONIA_TELEMETRY_OPTOUT=1` and `MSBUILDDISABLENODEREUSE=1`. `nuget.config` clears inherited sources and pins `globalPackagesFolder` to `.nuget/packages`.

## Backlog reconciliation

- `docs/Gerris-V1-TODO.md` holds the provided roadmap verbatim: 326 tasks (`grep -c '^- \[ \] G-'` → 326). The only additions are Markdown headings, list markers and a status legend. No requirement text was removed or relaxed.
- Environment constraints are recorded here and per task. They don't edit the requirements.
