# Install and provider prerequisites

**Status: not reproduced on a clean machine.** The steps below are taken from the repository. They have not been followed on a machine without the development setup, and the clean-machine check is blocked by B1–B8 (see [Status and blockers](#status-and-blockers)).

## Requirements

- .NET SDK 10.0.405 or a later patch. `global.json` pins the SDK with `rollForward: latestPatch`. Get it from the official site: https://dotnet.microsoft.com/download.
- Build and run through `scripts/dotnet`. The wrapper keeps the SDK, NuGet and CLI state inside the repository.

## Build and run

Desktop app:

```sh
./scripts/dotnet build src/Gerris.Desktop -c Release
./scripts/dotnet run --project src/Gerris.Desktop -c Release
```

Headless host (MCP over STDIO; setup and profiles are in [mcp.md](mcp.md)):

```sh
./scripts/dotnet run --project src/Gerris.Headless -c Release -- --workspace /path/to/workspace --profile programmer --stdio
```

## Data directory

Per-user files live in one folder: the platform's local application data folder under `Gerris`. Set `GERRIS_DATA_DIRECTORY` to use another folder. The folder holds the MCP token file, session and settings files, locks, and the workspace trust grants (`trust.json`). It is created when a file is first written.

## Workspace trust

A workspace is untrusted until you grant trust. Launching a debug session in an untrusted workspace is refused with `permission_denied`. Git operations that run hooks are gated the same way.

- Desktop app: use the **Trust Workspace** button in the debug toolbar, or the command **Workspace: Trust This Folder**.
- Headless host: it does not grant trust. Trust has to be granted in a desktop session that uses the same data directory.

## Language providers

Each language is served by an external provider command named in its definition (`src/Gerris.Languages/Definitions/Data/*.json`). The repository contains no installer for providers; install the command yourself. The table is checked against those definitions by `tests/Gerris.Architecture.Tests/InstallDocTests.cs`: each row's provider must match its definition.

<!-- languages:start -->
| Language | Name | Provider | Where to get it | License (as the vendor states it) | Unsupported |
| --- | --- | --- | --- | --- | --- |
| `csharp` | C# | `csharp-ls` | Upstream: https://github.com/razzmatazz/csharp-language-server (NuGet: https://www.nuget.org/packages/csharp-ls) | MIT, https://github.com/razzmatazz/csharp-language-server/blob/0.28.0/LICENSE | Razor (B1); debugging (B2) |
| `razor` | Razor | none | none configured | not applicable | No language server (B1); debugging (B2) |
| `css` | CSS | `vscode-css-language-server --stdio` | npm: https://www.npmjs.com/package/vscode-langservers-extracted (community, extracted from VS Code) | MIT, https://github.com/hrsh7th/vscode-langservers-extracted/blob/master/LICENSE | Only what the server provides; no debugging |
| `dockerfile` | Dockerfile | `docker-langserver --stdio` | npm: https://www.npmjs.com/package/dockerfile-language-server-nodejs (`bin` field: `docker-langserver`); source: https://github.com/rcjsuen/dockerfile-language-server-nodejs | MIT, https://github.com/rcjsuen/dockerfile-language-server-nodejs (npm `license` field) | Only what the server provides |
| `dotenv` | Environment | none | none configured | not applicable | No language server |
| `gitignore` | Ignore File | none | none configured | not applicable | No language server |
| `html` | HTML | `vscode-html-language-server --stdio` | npm: https://www.npmjs.com/package/vscode-langservers-extracted (community, extracted from VS Code) | MIT, https://github.com/hrsh7th/vscode-langservers-extracted/blob/master/LICENSE | Only what the server provides; no debugging |
| `ini` | INI | none | none configured | not applicable | No language server |
| `javascript` | JavaScript | `typescript-language-server --stdio` | https://github.com/typescript-language-server/typescript-language-server (unofficial, per its repository description; npm: https://www.npmjs.com/package/typescript-language-server) | Apache-2.0 (`package.json`); the LICENSE file also carries MIT for code copied from VS Code, https://github.com/typescript-language-server/typescript-language-server/blob/master/LICENSE | Browser and Node debugging (B3) |
| `javascriptreact` | JavaScript JSX | `typescript-language-server --stdio` | as above | as above | Browser and Node debugging (B3) |
| `json` | JSON | `vscode-json-language-server --stdio` | npm: https://www.npmjs.com/package/vscode-langservers-extracted (community, extracted from VS Code) | MIT, https://github.com/hrsh7th/vscode-langservers-extracted/blob/master/LICENSE | Only what the server provides |
| `less` | Less | none | none configured | not applicable | No language server |
| `makefile` | Makefile | none | none configured | not applicable | No language server |
| `markdown` | Markdown | none | none configured | not applicable | No language server |
| `msbuild` | MSBuild | none | none configured | not applicable | No language server |
| `powershell` | PowerShell | none | none configured; `pwsh` is not installed in the development environment (B7) | not applicable | No language server; no PowerShell runtime (B7) |
| `python` | Python | `pyright-langserver --stdio` | https://github.com/microsoft/pyright (npm: https://www.npmjs.com/package/pyright) | MIT, https://github.com/microsoft/pyright/blob/main/LICENSE.txt | Not installed in the development environment (B6); debugging (B6) |
| `sass` | Sass | none | none configured | not applicable | No language server |
| `scss` | SCSS | none | none configured | not applicable | No language server |
| `shellscript` | Shell Script | `bash-language-server start` | https://github.com/bash-lsp/bash-language-server (npm: https://www.npmjs.com/package/bash-language-server) | MIT, https://github.com/bash-lsp/bash-language-server (repository license) | Only what the server provides |
| `slnx` | Visual Studio Solution (XML) | none | none configured | not applicable | No language server |
| `solution` | Visual Studio Solution | none | none configured | not applicable | No language server |
| `sql` | SQL | none | none configured | not applicable | No language server |
| `toml` | TOML | none | none configured | not applicable | No language server |
| `typescript` | TypeScript | `typescript-language-server --stdio` | https://github.com/typescript-language-server/typescript-language-server (unofficial; npm: https://www.npmjs.com/package/typescript-language-server) | Apache-2.0 (`package.json`); the LICENSE file also carries MIT for code copied from VS Code, https://github.com/typescript-language-server/typescript-language-server/blob/master/LICENSE | Browser and Node debugging (B3) |
| `typescriptreact` | TypeScript JSX | `typescript-language-server --stdio` | as above | as above | Browser and Node debugging (B3) |
| `vue` | Vue | none | none configured | not applicable | No language server |
| `xml` | XML | none | none configured; no XML language server is installed (B8) | not applicable | No language server (B8) |
| `xslt` | XSLT | none | none configured | not applicable | No language server |
| `yaml` | YAML | `yaml-language-server --stdio` | https://github.com/redhat-developer/yaml-language-server (npm: https://www.npmjs.com/package/yaml-language-server) | MIT, https://github.com/redhat-developer/yaml-language-server (repository license) | Only what the server provides |
<!-- languages:end -->

Languages marked "none" have grammar or syntax support only; no provider runs for them.

## Configure a debug adapter

A language definition declares its debug adapter in a `debugAdapter` object with three keys: `type` (the name a
configuration in `.gerris/debug.json` uses), `command` (the adapter executable, found on `PATH` when it is not absolute),
and `args` (the arguments that make it speak the Debug Adapter Protocol over stdio). The built-in `csharp` and `python`
definitions declare `coreclr` and `python`. Their commands are not verified by running (B2): netcoredbg's
`--interpreter=vscode` mode is documented in its README (https://github.com/Samsung/netcoredbg), and debugpy's adapter
runs over stdio when started with `python3 -m debugpy.adapter` (https://github.com/microsoft/debugpy, `src/debugpy/adapter/__main__.py`).
To use a different adapter, or one installed elsewhere, override it as described in the next section, with an absolute
`command` if it is not on `PATH`.

### Use another language server or debug adapter

Put a JSON file in `<data directory>/languages` with the same `id` as a built-in language to replace its provider. Only the keys you write apply; the rest of the built-in definition stays. `"languageServer": null` turns the server off. A file can also claim a built-in extension or debugger type that no other definition contests. A second user file with the same `id` is rejected, and a workspace definition never replaces a built-in one. A file that is rejected leaves the built-in definition in place and records a diagnostic naming the file and the property. For example, `python.json` that switches Python to another server:

```json
{
  "id": "python",
  "languageServer": { "command": "my-pylsp", "args": [ "--stdio" ] }
}
```

## Unsupported capabilities

- **Razor and Blazor**: no Razor language server (B1). C# editing uses `csharp-ls`, which has no Razor support.
- **Debugging**: Gerris ships no debug adapter, and none has been run with it (B2). Until one is installed, starting a debug session answers `provider_unavailable` and names the missing command. Browser, Node and Blazor WASM debugging are not available (B3).
- **Python**: `pyright-langserver` and `debugpy` are not installed in the development environment (B6).
- **PowerShell**: no `pwsh` runtime (B7).
- **XML**: no XML language server (B8).
- **Platforms**: only macOS has been exercised. Windows x64 and ARM64 have not been run (B5).
- **Performance comparison**: the VS Code baseline has not been approved (B4).

## Licenses

The Gerris repository has no LICENSE file and no license statement, so the license of Gerris itself is not stated here. The provider licenses in the table are as their repositories or packages state them. Each link is the source the license came from.

## Status and blockers

Not reproduced on a clean machine. The blockers come from [the feasibility gate](decisions/G-011-feasibility-gate.md):

- B1: no standalone C#/Razor language server (`csharp-ls` has no Razor support).
- B2: no .NET debug adapter.
- B3: no js-debug, browser or Blazor WASM debugging stack.
- B4: VS Code baseline not approved.
- B5: no Windows x64 or ARM64 machine, and CI is not approved.
- B6: npm language servers and the Python venv not approved; this covers pyright and debugpy.
- B7: PowerShell (`pwsh`) not installed.
- B8: no XML language server.
