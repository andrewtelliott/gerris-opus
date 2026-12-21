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

## Platform checks not run

- Windows x64/ARM64: not run (B5).
- No real debug adapter process was started; the seam tests use a fake command. The real-process end-to-end test is G-188's remaining work.
- The `src/Gerris.Mcp` and `src/Gerris.Desktop` projects compile against the new `DebugAdapter` type but were not built in this change.
