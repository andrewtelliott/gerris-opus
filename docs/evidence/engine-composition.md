# Engine composition

Validation required: G-022 (desktop and headless resolve the same service implementations; headless loads no UI assembly); G-059 (engine close releases everything it owns; repeated close is safe); G-098 and G-287 (revoked workspace trust stops new execution through the engine path); nothing starts lazily on an empty workspace; closing a workspace ends its language servers and debug sessions without blocking the closing thread; launch in an untrusted workspace is refused before any process starts; a `.cs` document lease follows edits and stops at close.

## What was built and where

- `src/Gerris.Engine/GerrisEngine.cs`: composition root. Owns one instance of each shared service: `Workspaces`, `Languages`, `Terminals`, `Commands`, `Events`, `Debugging` (engine-wide `DebugSessionManager`), `Syntax`, `LanguageServers`, `Git`, and the optional `Trust`, `StartupProjects` and `Settings` stores (created only when `EngineOptions.DataDirectory` is set; `Settings` is `settings.json` there). `DebugConfigurations` (`DebugConfigurationStore`) is always present and reads the open workspace's `.gerris/debug.json`. Per open workspace: `Execution` (`ExecutionService`, trust checked on every start) and `Breakpoints`. `EngineOptions` gained `DataDirectory` and `DebugAdapters` (trusted adapter commands by type; a missing type yields `provider_unavailable` naming the setting). Launch requires a trusted open workspace (`permission_denied` otherwise). Closing the workspace (`OnWorkspaceChanged(null)`) ends the language servers for the closed root and every listed debug session, waiting at most 5 seconds in total; then it releases execution and breakpoints. `Dispose` is idempotent.
- `src/Gerris.Engine/DebugConfigurationStore.cs`: reads `.gerris/debug.json` (`{"configurations":[...]}`), untrusted input, 256 KiB limit, comments and trailing commas accepted. Each entry is a `DebugConfiguration` (validated against the configured adapter types) or a `CompoundDebugConfiguration` (has `configurations`). One diagnostic per bad entry (`Path` such as `$.configurations[1]`), duplicate names rejected. The file is reparsed when its path, size or write time changes. Listing does not depend on trust; launch still does.
- `src/Gerris.Engine/SyntaxService.cs`: one `SyntaxSession` per open document, keyed by reference, fed the single change since the previous lease (several changes, or none, mean a full parse); released when the document closes. Shares one `GrammarStore`, `SyntaxParser` and `TreeSitterHighlighter`.
- `tests/Gerris.Architecture.Tests/EngineCompositionTests.cs`: 15 tests (listed below).

## Tests

- `Create_NoWorkspaceOpened_StartsNoExecutionBreakpointsOrDebugSession`: nothing starts before a workspace opens.
- `Create_WithoutDataDirectory_NothingPersistedAndWorkspaceNotTrusted`: no data directory means no trust store and an untrusted workspace.
- `Execution_RevokedTrust_StartIsDeniedThroughEngine`: granted trust allows the start path; revoking makes `Execution.Start` return `permission_denied`.
- `Workspace_Closed_ReleasesExecutionAndBreakpoints`: closing the workspace releases execution and breakpoints.
- `Workspace_Closed_EndsLanguageServerProcess`: a language server acquired for the workspace exits after the workspace closes (fake process `sleep-forever`, bounded wait).
- `Debugging_LaunchInUntrustedWorkspace_PermissionDeniedBeforeAdapterStarts`: launch in an untrusted workspace returns `permission_denied`; the adapter path points at a missing file, so a start attempt would fail differently.
- `Debugging_LaunchInTrustedWorkspace_PassesTrustGateToAdapterStart`: after `Trust.Grant`, the same launch is no longer refused by the gate (it fails at spawn, on the missing adapter file, not with `permission_denied`).
- `Debugging_AttachToUnconfiguredAdapterType_ProviderUnavailableNamesTheCommand`: an unconfigured adapter type fails with a message naming `EngineOptions.DebugAdapters`.
- `Syntax_DocumentWithoutGrammar_LeaseIsUnsupported`: a plain text document has no grammar and fails with `unsupported`.
- `Syntax_CsDocumentEditedThenClosed_LeaseFollowsEditThenNotFound`: a `.cs` lease, an edit, a second lease with the same version and a new tree, a close (discarding the dirty edit), then a lease that fails with `not_found`.
- `DebugConfigurations_EntryAndCompound_ListedWithoutTrust`: one launch entry and one compound listed, no diagnostics, in an untrusted workspace.
- `DebugConfigurations_InvalidEntry_DiagnosticAndValidEntryKept`: an entry with an unknown type is reported at its path; the valid entry is kept.
- `DebugConfigurations_NoWorkspace_Empty`: no open workspace gives an empty result.
- `DebugConfigurations_FileChangedAfterRead_ReloadsEntries`: a changed file is reparsed on the next read.
- `Dispose_CalledTwice_SecondCallIsNoOp`: a repeated dispose is a no-op.

Existing tests cover the remaining points: `HostCompositionTests` (G-022 parity and headless assembly list), `EngineShutdownTests` (G-059 release and discard).

Targeted filter: `FullyQualifiedName~EngineCompositionTests`

Result: 15 passed, 0 failed (`EngineCompositionTests` filter). Build of `tests/Gerris.Architecture.Tests`: zero warnings.

## Not covered

- Closing a workspace does not end a debug session that is still starting. `DebugSessionManager.List()` returns only sessions past the DAP handshake, and no DAP-speaking fake process exists, so the close path cannot be tested end to end. A manager-level terminate-all in `Gerris.Debugging` would close the gap; that is outside this slice.
- A trusted launch is not observed to start a process. The test only shows the gate passes and the spawn fails on the missing adapter file; a real start waits for a DAP handshake.
- No real debug adapter was run. Syntax release is observed only through the lease result, not the internal tree refcount.
- `Settings` is null without a data directory, as `Trust` is. Main's notes asked for in-memory defaults in that case; that is not implemented.
