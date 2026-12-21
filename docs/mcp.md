# MCP setup

`gerris-headless` serves the Gerris workspace to an MCP client over STDIO or over loopback Streamable HTTP. The tool
list and its schemas are in [mcp-tools.md](mcp-tools.md), generated from the code.

## Start the host

```text
gerris-headless --workspace <path> [--profile <name>] --stdio
gerris-headless --workspace <path> [--profile <name>] --http --token-file <path> [--port <n>]
```

- `--workspace` is required. The path is opened as the workspace.
- Exactly one of `--stdio` or `--http` is required.
- `--profile` is one of `readonly` (default), `programmer`, `debug` or `full`. See [Profiles](#profiles).
- `--data-dir <path>` sets the engine's data directory.
- `--token-file` and `--port` are rejected without `--http`. `--http` requires `--token-file`.
- `--describe`, `--version` and `--help` print and exit.

Invalid arguments exit with code 2 and print `usage:` on stderr.

## STDIO

With `--stdio` the client launches the host and talks MCP over its stdin and stdout. Logs go to stderr only, so stdout
carries nothing but protocol messages. The host exits with code 0 when stdin reaches end of file.

Configure your client to run the command above with `--stdio`. Use an absolute path for `--workspace`.

## HTTP

With `--http` the host listens on `127.0.0.1` only, at `http://127.0.0.1:<port>/mcp`. The port defaults to an
ephemeral port. The host prints the address on stderr as `gerris-headless: MCP at <url>/mcp`, so use `--port` when the
client needs a fixed address.

The bearer credential is written to the file named by `--token-file`:

- The file must not already exist, so a credential file is never overwritten.
- The file must lie outside the workspace.
- It is created owner-only where the platform supports it, and removed when the host exits.
- The credential is random and is not written anywhere else.

Every request must carry `Authorization: Bearer <credential>`, where the credential is the file's contents. Admission
rules:

- Missing or wrong credential: `401` with `WWW-Authenticate: Bearer`.
- `Host` other than `127.0.0.1` or `localhost`, or an `Origin` that is not a loopback `http` origin: `403`, even with a
  valid credential.

The examples below run over both transports. The HTTP client reads the credential from the token file and sends it on
every request.

## Profiles

A profile fixes the scopes of a session. `tools/list` shows only the tools the scopes allow, and a call to any other
tool returns `permission_denied`.

| Profile | Scopes |
| --- | --- |
| `readonly` | Read |
| `programmer` | Read, Edit, Execute |
| `debug` | Read, Debug, Execute |
| `full` | Read, Edit, Debug, Execute, Configure |

Which tool needs which scope is listed per tool in [mcp-tools.md](mcp-tools.md).

## Ids, versions, paging and errors

- **Ids.** `get_workspace` returns the `workspaceId` that every later call uses. `run_tests`, `build_project` and
  transactions return `runId`, `operationId` and `transactionId`.
- **Versions.** Reads return a document `version`. Writes take an `expectedVersion`. If the document changed since that
  version, the write fails with `stale_version` and changes nothing. Read the document again and retry.
- **Paging.** List and search results return `nextCursor`. Pass it back unchanged to get the next page. A `nextCursor`
  of null means the last page. A page is at most 64 KiB. A cursor from an older version is `stale_version`: start
  again without a cursor.
- **Positions.** Position inputs are `offset`: a UTF-16 offset from 0 in the document. Result positions are 1-based `line`
  and `column` with UTF-16 `offset` and `length`; when a column cannot be converted, `column` and `offset` are omitted and
  `characterUnknown` is true.
- **Errors.** A failed tool call returns `isError: true` and the structured content `{"code","message","details"}`. The
  codes are the ones in `src/Gerris.Core/Results/OperationError.cs`, for example `invalid_argument`, `not_found`,
  `stale_version`, `permission_denied`, `unsupported`. A call to an unknown tool name, or a malformed call, is a
  JSON-RPC protocol error with code `-32602` and no tool result.

## Examples

Each block below is a JSON object with a `tool` key. It is an executable example: the test suite runs every block
over STDIO and over HTTP against the real host and checks the result.

Block keys:

- `tool`, `arguments`: the call.
- `profile`: the profile the host runs with. Default `programmer`. A change of profile restarts the host on the same
  workspace.
- `capture`: values to keep for later blocks, as a map from name to a dotted path in the result (`items.0.id`). A
  top-level argument whose value is exactly `$name` takes the captured value.
- `expect`: values the structured result must contain, by dotted path.
- `expectError`: the error code the call must return.
- `pollWhile`: `{"field": "value"}`. The call is repeated until the field no longer has that value.

### Read

```json
{"tool": "get_workspace", "arguments": {}, "capture": {"workspaceId": "workspaceId"}}
```

### Edit

Create a file, then replace it. The write is conditional on the version read before it.

```json
{"tool": "create_file", "arguments": {"workspaceId": "$workspaceId", "path": "notes.txt", "text": "one\ntwo\n"}}
```

```json
{"tool": "read_document", "arguments": {"workspaceId": "$workspaceId", "path": "notes.txt", "maxLines": 2}, "capture": {"version": "version"}, "expect": {"text": "one\ntwo\n"}}
```

```json
{"tool": "replace_document", "arguments": {"workspaceId": "$workspaceId", "path": "notes.txt", "expectedVersion": "$version", "text": "one\nthree\n"}}
```

A write with a version that is no longer current fails and changes nothing:

```json
{"tool": "replace_document", "arguments": {"workspaceId": "$workspaceId", "path": "notes.txt", "expectedVersion": "$version", "text": "stale\n"}, "expectError": "stale_version"}
```

### Test

The example creates a small MSTest project, lists its test configurations, runs them and waits for the run to finish.
The run needs the MSTest package, as for any MSTest project.

Running commands needs the workspace to be trusted. The user grants trust in the desktop app, which stores it in
`trust.json` in the data directory. Start the host with `--data-dir` pointing at that directory to read the grant. The
host never grants trust itself. Without a grant, `run_tests` returns `permission_denied`.

```json
{"tool": "create_file", "arguments": {"workspaceId": "$workspaceId", "path": "Fixture.Tests.csproj", "text": "<Project Sdk=\"Microsoft.NET.Sdk\">\n  <PropertyGroup>\n    <TargetFramework>net10.0</TargetFramework>\n    <ImplicitUsings>enable</ImplicitUsings>\n    <Nullable>enable</Nullable>\n  </PropertyGroup>\n  <ItemGroup>\n    <PackageReference Include=\"MSTest\" Version=\"4.5.3\" />\n    <Using Include=\"Microsoft.VisualStudio.TestTools.UnitTesting\" />\n  </ItemGroup>\n</Project>\n"}}
```

```json
{"tool": "create_file", "arguments": {"workspaceId": "$workspaceId", "path": "FixtureTests.cs", "text": "[TestClass]\npublic sealed class FixtureTests\n{\n    [TestMethod]\n    public void Passes() => Assert.AreEqual(2, 1 + 1);\n}\n"}}
```

```json
{"tool": "list_test_configurations", "arguments": {"workspaceId": "$workspaceId"}, "capture": {"profileId": "items.0.id"}, "expect": {"items.0.runner": "mstest"}}
```

```json
{"tool": "run_tests", "arguments": {"workspaceId": "$workspaceId", "profileId": "$profileId"}, "capture": {"runId": "runId"}}
```

```json
{"tool": "get_test_status", "arguments": {"workspaceId": "$workspaceId", "runId": "$runId"}, "pollWhile": {"status": "running"}, "expect": {"status": "completed", "passed": 1, "failed": 0}}
```

### Debug

A debug adapter is declared by a language definition with a `debugAdapter` object (`type`, `command`, `args`). A
configuration in `.gerris/debug.json` names that type. Save this definition as `demo.json` in the `languages` folder of
the data directory the host runs with (`--data-dir`):

```jsonc
{
  "id": "demo",
  "name": "Demo",
  "extensions": [".demo"],
  "debugAdapter": {
    "type": "demo",
    "command": "/absolute/path/to/your/debug-adapter",
    "args": ["--interpreter=vscode"]
  }
}
```

Put your real debug adapter in `command` (an absolute path) and the arguments it needs to speak DAP over stdio in `args`.
The documentation test replaces both with the fake debug adapter in `Gerris.FakeProcess`, so these examples run without a
real adapter installed. Launching needs a trusted workspace; the test grants trust as it does for `run_tests`.
Breakpoints, stepping, continue, pause and events need a program to step through, so no example here reaches them.

The `debug` profile cannot edit. The configuration file is therefore written under `full`, which has the Edit scope.

```json
{"tool": "get_workspace", "profile": "full", "arguments": {}, "capture": {"workspaceId": "workspaceId"}}
```

```json
{"tool": "create_file", "profile": "full", "arguments": {"workspaceId": "$workspaceId", "path": ".gerris/debug.json", "text": "{\"configurations\":[{\"name\":\"run\",\"type\":\"demo\",\"request\":\"launch\"}]}\n"}}
```

```json
{"tool": "get_workspace", "profile": "debug", "arguments": {}, "capture": {"workspaceId": "workspaceId"}}
```

```json
{"tool": "list_debug_configurations", "profile": "debug", "arguments": {"workspaceId": "$workspaceId"}, "expect": {"diagnosticCount": 0, "items.0.name": "run", "items.0.request": "launch"}}
```

```json
{"tool": "start_debugging", "profile": "debug", "arguments": {"workspaceId": "$workspaceId", "configurationName": "run"}, "capture": {"sessionId": "sessions.0.id"}}
```

```json
{"tool": "list_debug_sessions", "profile": "debug", "arguments": {"workspaceId": "$workspaceId"}, "expect": {"items.0.name": "run", "items.0.type": "demo"}}
```

```json
{"tool": "stop_debugging", "profile": "debug", "arguments": {"workspaceId": "$workspaceId", "sessionId": "$sessionId"}}
```

```json
{"tool": "list_debug_sessions", "profile": "debug", "arguments": {"workspaceId": "$workspaceId"}, "expect": {"items": []}}
```

```json
{"tool": "stop_debugging", "profile": "debug", "arguments": {"workspaceId": "$workspaceId", "sessionId": "no-such-session"}, "expectError": "not_found", "expect": {"details.reason": "unknown_session"}}
```

### Profile gating

The `readonly` profile cannot edit. The call is refused with `permission_denied` and the file is not changed. This
section runs last because it restarts the host under the `readonly` profile.

```json
{"tool": "get_workspace", "profile": "readonly", "arguments": {}, "capture": {"workspaceId": "workspaceId"}}
```

```json
{"tool": "create_file", "profile": "readonly", "arguments": {"workspaceId": "$workspaceId", "path": "refused.txt", "text": "x"}, "expectError": "permission_denied"}
```
