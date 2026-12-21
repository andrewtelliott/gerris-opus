# G-188 — Debug adapter configuration (groundwork)

Validation required: Integration: launch real console fixture, hit breakpoint, step and set variable; assert changed program output.

This file covers the adapter configuration that G-188's launch profile depends on. The end-to-end launch with a real process is not part of this entry.

- `src/Gerris.Languages/Definitions/LanguageDefinition.cs`: a language definition may declare `"debugAdapter": {"type", "command", "args", "env"}`. `DebugAdapterSetting` carries it and exposes `Provider` as a `ProviderCommand`, so the same resolver used for language servers resolves the executable.
- `src/Gerris.Languages/Definitions/LanguageDefinitionReader.cs`: validates `debugAdapter.type` (identifier with `-`, `_`, `.`) and the command through the shared provider check.
- `src/Gerris.Languages/Definitions/LanguageRegistry.cs`: indexes adapter types. The first definition to claim a type wins; a later definition that claims a claimed type is rejected as a whole, like extensions and file names. `FindDebugAdapter(type)` returns a `DebugAdapterBinding` (command and definition origin); `DebugAdapterTypes` lists the declared types.
- `src/Gerris.Engine/GerrisEngine.cs`: `StartDebugAdapterAsync` uses the `EngineOptions.DebugAdapters` host override first, then the registry. The resolver refuses a workspace-origin command unless the workspace is trusted. A missing type raises `ProviderUnavailable` naming the type, the config key `debugAdapter` and the definitions folder (`reason=adapter_not_configured`). A resolver failure names the type and command. The debug-type catalogue merges the override keys with the registry's types.
- `src/Gerris.Languages/Providers/ProviderDiagnostics.cs`: a debug adapter is a `PrerequisiteKind.DebugAdapter` with the type in its name and message ("No debug adapter for type 'X' is configured for this language." when undeclared; "cannot start" when its command fails).
- No built-in adapter is shipped. `csharp.json` declares only a language server. No adapter binary was verified on this machine (B2), so none is claimed.
- Tests:
  - `tests/Gerris.Languages.Tests/Definitions/LanguageDefinitionReaderTests.cs`: parses `debugAdapter`; rejects an invalid type and a blank command.
  - `tests/Gerris.Languages.Tests/Definitions/LanguageRegistryTests.cs`: a claimed type rejects the later definition; `FindDebugAdapter` returns command and origin.
  - `tests/Gerris.Architecture.Tests/DebugAdapterConfigurationTests.cs`: a type declared in the data directory starts its command with args through the engine seam; the host override wins; a missing command reports type, command and `debugAdapter`; `ProviderDiagnostics` reports the prerequisite as missing.
  - `tests/Gerris.Architecture.Tests/EngineCompositionTests.cs`: the unconfigured-type message names the language definition instead of `EngineOptions.DebugAdapters`.

Targeted filter: `FullyQualifiedName~DebugAdapterConfigurationTests|FullyQualifiedName~LanguageRegistryTests|FullyQualifiedName~LanguageDefinitionReaderTests|FullyQualifiedName~ProviderDiagnosticsTests|FullyQualifiedName~EngineCompositionTests`
Platform scope: in-memory and fake-process tests on macOS ARM64.

Results: `Gerris.Languages.Tests` full: Passed 757, Failed 0. `Gerris.Architecture.Tests` full: Passed 91, Failed 0. Zero build warnings in both.

## End-to-end with a real process (point 3)

The adapter is declared in a user language definition in the data directory (`debugAdapter` type `demo-dap`, command `Gerris.FakeProcess`, args `dap:demo-output`). `.gerris/debug.json` launches it on a trusted project with a breakpoint on line 2. No `AdapterProcessStarter` seam is used. The adapter reports its pid as console output; the tests check it is alive while the session is stopped and gone afterwards.

- `tests/Gerris.Architecture.Tests/DebugAdapterEndToEndTests.cs`: breakpoint verified and stop; a variable set and the output after continue; closing the workspace ends the pid; host exit ends the pid. Engine-level. (`Stop` ending the pid is checked in the headless and Desktop tests.)
- `tests/Gerris.Headless.Tests/HeadlessStdioTests.cs`: `Stdio_DebugProfileUserAdapter_BreakpointStopOutputAndStopEndToEnd` (MCP `set_breakpoint`, `start_debugging`, `wait_for_debug_event`, `get_debug_output`, `stop_debugging`) and `Stdio_HostExitWithSessionRunning_AdapterProcessGone` (stdin EOF).
- `tests/Gerris.Desktop.Tests/DebugAdapterRealProcessTests.cs`: `Toolbar_UserAdapter_StartBreakpointStopEndsTheAdapterProcess`, Start and Stop through the toolbar buttons.
- Commits: `2646401`, `a8cd761`, `ce9564c` (start-time breakpoint statuses), `eca2497` (flow test), `9c432c6` (headless), `18b9153` (Desktop).
- Results: Architecture `DebugAdapterEndToEndTests` Passed 3, Failed 0. Headless full Passed 44, Failed 0. Desktop full Passed 724, Failed 0. Gerris.Debugging.Tests full Passed 427, Failed 0. Zero build warnings in each.

Targeted filter: `FullyQualifiedName~DebugAdapterEndToEndTests|FullyQualifiedName~Stdio_DebugProfileUserAdapter|FullyQualifiedName~Stdio_HostExitWithSessionRunning|FullyQualifiedName~DebugAdapterRealProcessTests`

## Missing adapter (point 4)

- A type no definition declares: the start fails with `ProviderUnavailable`, naming the type, the config key `debugAdapter` and the definitions folder (`reason=adapter_not_configured`).
- A declared command that does not resolve: `ProviderDiagnostics` reports the debug adapter prerequisite as `missing` with the type, the command and `"debugAdapter"` in its message. A language with no `debugAdapter` reports `not_configured` with the same key named. The language server prerequisite names `"languageServer"` the same way.
- `get_language_provider_setup_guidance` returns those prerequisites. Test: `McpLanguageProviderToolsTests.GetLanguageProviderSetupGuidance_MissingDebugAdapter_NamesTypeCommandAndConfigKey`.
- Tests: `tests/Gerris.Architecture.Tests/DebugAdapterConfigurationTests.cs` (`Attach_MissingCommand_ProviderUnavailableNamesTypeCommandAndConfigKey`, `Describe_MissingDebugAdapter_ReportsTypeAndCommandInDebugPrerequisite`); `tests/Gerris.Mcp.Tests/McpLanguageProviderToolsTests.cs`.
- Results: `Gerris.Languages.Tests` Passed 757, Failed 0; `Gerris.Architecture.Tests` Passed 94, Failed 0; `Gerris.Mcp.Tests` Passed 533, Failed 0. Zero build warnings.
- Not covered: a language whose type is undeclared yet is named by a launch configuration. `ProviderDiagnostics` describes declared adapters per language; the undeclared-type case is the engine's `ProviderUnavailable` above.

## Documented debug example (point 5)

- `docs/mcp.md` "Debug" now declares a user language definition in a `jsonc` block (not executed as a doc example). `McpDocExamplesTests` writes that block to `languages/demo.json` in the data directory, with `command` and `args` replaced by `FakeProcess` in `dap:` mode, before any host starts. The reader's real adapter is what `command` takes in real use; the test does not run it.
- The debug examples run against the real host: `create_file` writes `.gerris/debug.json`, `start_debugging` captures `sessions.0.id`, `list_debug_sessions` shows `run`/`demo`, `stop_debugging` takes the captured id, and the list is empty again. The `not_found` example still runs last.
- `docs/install.md` "Configure a debug adapter" describes the `debugAdapter` keys. The built-in `csharp` (`coreclr`: `netcoredbg --interpreter=vscode`, README https://github.com/Samsung/netcoredbg) and `python` (`python`: `python3 -m debugpy.adapter`, https://github.com/microsoft/debugpy, `src/debugpy/adapter/__main__.py`) entries are not verified by running (B2).
- Results: `Gerris.Headless.Tests` Passed 44, Failed 0 (`McpDocExamplesTests` 2 of 2). `Gerris.Languages.Tests` Passed 757, Failed 0; `Gerris.Architecture.Tests` Passed 94, Failed 0. Zero build warnings.
- Targeted filter: `FullyQualifiedName~McpDocExamplesTests`

## Platform checks not run

- Windows x64/ARM64: not run (B5).
- No real debug adapter binary (netcoredbg, debugpy) was run; every real-process test uses `Gerris.FakeProcess`.
- The Mcp and Desktop projects build clean; the Desktop toolbar test is the only UI-level real-process run.
