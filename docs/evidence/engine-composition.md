# Engine composition

Validation required: G-022 (desktop and headless resolve the same service implementations; headless loads no UI assembly); G-059 (engine close releases everything it owns; repeated close is safe); G-098 and G-287 (revoked workspace trust stops new execution through the engine path); nothing starts lazily on an empty workspace.

## What was built and where

- `src/Gerris.Engine/GerrisEngine.cs`: composition root. Owns one instance of each shared service: `Workspaces`, `Languages`, `Terminals`, `Commands`, `Events`, `Debugging` (engine-wide `DebugSessionManager`), `Syntax`, `LanguageServers`, `Git`, and the optional `Trust` and `StartupProjects` stores (created only when `EngineOptions.DataDirectory` is set). Per open workspace: `Execution` (`ExecutionService`, trust checked on every start) and `Breakpoints`. `EngineOptions` gained `DataDirectory` and `DebugAdapters` (trusted adapter commands by type; a missing type yields `provider_unavailable` naming the setting). Launch requires a trusted open workspace (`permission_denied` otherwise). `Dispose` is idempotent: terminals, debug sessions, language servers, syntax sessions, then workspace close with discard.
- `src/Gerris.Engine/SyntaxService.cs`: one `SyntaxSession` per open document, keyed by reference, fed the single change since the previous lease (several changes, or none, mean a full parse); released when the document closes. Shares one `GrammarStore`, `SyntaxParser` and `TreeSitterHighlighter`.
- `tests/Gerris.Architecture.Tests/EngineCompositionTests.cs`: seven tests (listed below).

## Tests

- `Create_NoWorkspaceOpened_StartsNoExecutionBreakpointsOrDebugSession`: nothing starts before a workspace opens.
- `Create_WithoutDataDirectory_NothingPersistedAndWorkspaceNotTrusted`: no data directory means no trust store and an untrusted workspace.
- `Execution_RevokedTrust_StartIsDeniedThroughEngine`: granted trust allows the start path; revoking makes `Execution.Start` return `permission_denied`.
- `Workspace_Closed_ReleasesExecutionAndBreakpoints`: closing the workspace releases execution and breakpoints.
- `Debugging_AttachToUnconfiguredAdapterType_ProviderUnavailableNamesTheCommand`: an unconfigured adapter type fails with a message naming `EngineOptions.DebugAdapters`.
- `Syntax_DocumentWithoutGrammar_LeaseIsUnsupported`: a plain text document has no grammar and fails with `unsupported`.
- `Dispose_CalledTwice_SecondCallIsNoOp`: a repeated dispose is a no-op.

Existing tests cover the remaining points: `HostCompositionTests` (G-022 parity and headless assembly list), `EngineShutdownTests` (G-059 release and discard).

Targeted filter: `FullyQualifiedName~EngineCompositionTests`

Result: 7 passed, 0 failed. Whole `tests/Gerris.Architecture.Tests`: 39 passed, 0 failed. Build: zero warnings.

## Platform checks not run

- No real debug adapter was run; the composition test uses an unconfigured type only. Launch-with-untrusted is not directly tested here.
- Syntax release on document close is not observed by a test (the release path exists; a test would need a grammar, and none is installed on this machine).
