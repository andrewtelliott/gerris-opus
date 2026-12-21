# Architecture

## Projects

An arrow `A --> B` means project A has a `ProjectReference` to project B. `tests/Gerris.Architecture.Tests` checks this diagram against the `src/` project files.

```mermaid
flowchart TD
  Core["Gerris.Core"]
  Platform["Gerris.Platform"]
  Languages["Gerris.Languages"]
  Debugging["Gerris.Debugging"]
  Tools["Gerris.Tools"]
  Engine["Gerris.Engine"]
  Mcp["Gerris.Mcp"]
  Headless["Gerris.Headless"]
  Desktop["Gerris.Desktop"]
  Platform --> Core
  Languages --> Core
  Languages --> Platform
  Debugging --> Core
  Debugging --> Platform
  Tools --> Core
  Tools --> Platform
  Engine --> Core
  Engine --> Platform
  Engine --> Languages
  Engine --> Debugging
  Engine --> Tools
  Mcp --> Engine
  Headless --> Engine
  Headless --> Mcp
  Desktop --> Engine
  Desktop --> Mcp
```

`Gerris.Core` has no project references. `Gerris.Headless` and `Gerris.Core` must not reference Avalonia; only `Gerris.Desktop` may reference Avalonia packages. Both rules are enforced by `ProjectBoundaryTests`.

## Engine

`GerrisEngine` (`src/Gerris.Engine/GerrisEngine.cs`) is the composition root. It is created with `GerrisEngine.Create(EngineOptions)` and nothing starts until a caller asks: no process, watcher or grammar is loaded at construction. Desktop (`src/Gerris.Desktop/Program.cs`) and headless (`src/Gerris.Headless/Program.cs`) each create one engine and expose the same services.

| Property | Type | Owner and lifetime | Disposed by `GerrisEngine.Dispose` |
|---|---|---|---|
| `Commands` | `CommandRegistry` | engine | no |
| `Events` | `EventStream<EngineEvent>` | engine | no |
| `Workspaces` | `WorkspaceService` | engine; the single open workspace | closed with `DirtyClosePolicy.Discard` |
| `Execution` | `ExecutionService?` | open workspace; null with no workspace | with the workspace |
| `TestRuns` | `TestRunService?` | open workspace; null with no workspace | with the workspace |
| `Breakpoints` | `BreakpointStore?` | open workspace; null with no workspace | no disposal |
| `Languages` | `LanguageRegistry` | engine | no |
| `Options` | `EngineOptions` record | the caller that created the engine | no |
| `Time` | `TimeProvider` | `EngineOptions.Time`, or the system clock | no |
| `PathRules` | `PathRules` record | engine | not disposable |
| `Terminals` | `TerminalService` | engine | yes |
| `Debugging` | `DebugSessionManager` | engine; shared by all workspaces | yes (`DisposeAsync`) |
| `DebugConfigurations` | `DebugConfigurationStore` | engine | no |
| `Syntax` | `SyntaxService` | engine | yes |
| `LanguageServers` | `LanguageServerHost` | engine; shared by all workspaces | yes |
| `LanguageSessions` | `LanguageSessions` | engine; one session per workspace root and language, closed with the workspace or when its trust is revoked | yes, before `LanguageServers` |
| `Git` | `GitCli` | engine | no |
| `Trust` | `WorkspaceTrustStore?` | engine; null without a data directory | no |
| `StartupProjects` | `StartupProjectStore?` | engine; null without a data directory | no |
| `Settings` | `SettingsStore?` | engine; null without a data directory | no |
| `Recovery` | `RecoveryJournal?` | engine; null without a data directory, or when `RecoveryError` says another session holds it | yes: `EndSession`, then dispose, before the workspace closes |
| `RecoveryError` | `OperationError?` | engine; set when a data directory was given but the journal could not be opened | no |

`Dispose` is idempotent. It disposes terminals, debug sessions, language servers and syntax sessions, then closes the open workspace, which releases its execution and documents.

Opening a workspace creates `Execution`, `TestRuns` and `Breakpoints`. Closing it ends the workspace's language servers and debug sessions (see threading below).

Without `EngineOptions.DataDirectory`, `Trust`, `StartupProjects`, `Settings` and `Recovery` are null and no workspace is trusted. Desktop passes `UserData.Folder` as its data directory.

## Threading

- `GerrisEngine.Dispose` and workspace close block the calling thread for at most 5 seconds while processes stop. A process still stopping after that continues stopping in the background.
- `WorkspaceService` raises `CurrentChanged` synchronously on the thread that opens or closes the workspace. The engine's handler runs on that thread.
- Trust is evaluated on every process start, not cached: `ExecutionService` receives the engine's `IsTrusted` method.

## Trust

- Workspace trust is a grant stored in `trust.json` in the data directory. `IsTrusted` returns false when no data directory is set.
- A provider command (language server or debug adapter) becomes a process only through `ProviderExecutableResolver.Resolve`. Configuration read from the workspace is refused unless the workspace is trusted. An executable inside the workspace runs only when the workspace is trusted, whoever configured it.
- A debug launch requires a trusted open workspace. A debug adapter type runs only if the host maps it in `EngineOptions.DebugAdapters`; an unmapped type is `provider_unavailable`.

## MCP scopes

A client connects with a profile (`McpProfile`), which grants a set of `McpScopes` flags:

| Profile | Scopes |
|---|---|
| `ReadOnly` | `Read` |
| `Programmer` | `Read`, `Edit`, `Execute` |
| `Debug` | `Read`, `Debug`, `Execute` |
| `Full` | all five |

The scopes are `Read`, `Edit`, `Debug`, `Execute` and `Configure`. A tool is callable when the grant contains every scope it requires (`McpToolCatalog.IsAllowed`). Scopes gate MCP tools only; path confinement and workspace or provider trust are enforced by the engine services regardless of scope.

## Extension points

A V2 extension would plug into the existing data-driven points below. The V1 code adds no new extension interface.

- Language definitions: `LanguageRegistry.Load(params DefinitionDirectory[])`, with `DefinitionOrigin` (`BuiltIn`, `User`, `Workspace`) setting the trust rule for each source.
- Debug adapters: the host-supplied `EngineOptions.DebugAdapters` map from adapter type to `ProviderCommand`.
- Provider commands: `ProviderExecutableResolver.Resolve`, the only path from a configured command to a process.

Trusted DLL extension loading and a public extension SDK are deferred to V2. The V1 code has no assembly-loading path.
