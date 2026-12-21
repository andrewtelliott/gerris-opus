# LSP result normalization (G-119, G-122, G-123, G-124, G-126, G-127, G-128, G-129)

Validation required: the LSP result normalizers (completion, hover, signature help, locations, document symbols, publishDiagnostics) turn raw 3.17 `JsonElement` results into bounded internal records; the request layer (G-119 request wiring) and engine wiring are not part of this slice.

- `src/Gerris.Languages/Lsp/Results/`, namespace `Gerris.Languages.Lsp.Results`, all `internal`, no client or transport:
  - `LspResultJson.cs`: `LspLimits` (bounds: 5000 completion items, 100 additional edits, 100 commit characters, 16 completion tags, 10000 locations, 10000 diagnostics, 100 related information, 10000 symbol nodes, depth 64, 100 markup segments, 100 signatures, 500 parameters, 32 KiB markup), JSON readers, `TryOptional` (class members), `TryOptionalValue` (value-type members), `ReadItems` (drops over-limit items), `TryArray` (fails the whole array), `Malformed`.
  - `LspPositions.cs`: `LspPosition`, `LspRange`, `LspPositionConversion` (maps LSP positions to snapshot offsets using the core `TextCoordinates` rules for UTF-16, UTF-32 and UTF-8; clamps the character to line content end; fails when the line is beyond the document or the position splits a surrogate pair).
  - `LocationResults.cs`: `LspDocumentUri(Uri, AbsolutePath? FilePath)`, `LspLocation`, `LocationResult`; accepts `Location`, `LocationLink`, and arrays of either. `FilePath` is set through `LspFileUri.TryToPath`; a `file:` URI that does not map to a valid path is external.
  - `LspMarkup.cs`: `MarkupKind`, `MarkupSegment`, `LspMarkup`. Markdown output escapes `<` and `>` only outside code: fenced blocks (3+ backticks or tildes, closed by the same character at least as long, with no info string on the closer) and inline code spans (closed by a backtick run of equal length) are copied unchanged. Plain text in markdown output is escaped in full (ASCII punctuation backslash-escaped). Output capped at 32 KiB without splitting a surrogate pair.
  - `HoverResults.cs`: `HoverResult`, `HoverResults.Normalize` (`null` result gives `null`).
  - `CompletionResults.cs`: `CompletionItemResult`, `CompletionResult`, `LspTextEdit`, `LspEditRange`; supports `itemDefaults` (`editRange`, `textEditText`, `insertTextFormat`). Keeps `data` (deep copy via `Clone()`), `preselect`, `deprecated`, `commitCharacters` and `tags`; defaults are false and empty. An item whose additional edits, commit characters or tags are malformed or over their limit is dropped whole, never truncated.
  - `SignatureHelpResults.cs`: `SignatureInformation`, `SignatureParameter`, `SignatureHelpResult`; remaps `activeSignature` and `activeParameter` to kept entries, falling back to 0; slices offset-based parameter labels.
  - `SymbolResults.cs`: `SymbolNode(Name, Kind, ContainerName, Document, Range, SelectionRange, Children)`, `SymbolResult`; accepts `DocumentSymbol`, `SymbolInformation` and `WorkspaceSymbol` (whose `location` may be `{ uri }` with a null `Range`); shared node budget and depth limit.
  - `DiagnosticResults.cs`: `LspDiagnostic`, `DiagnosticRelatedInfo`, `PublishDiagnosticsResult`.
- Failure contract: a malformed top-level shape returns `ProviderFailure`; a conversion failure returns `InvalidArgument`; a malformed item is dropped and counted in `DroppedItems`. JSON `null` on an optional member counts as absent.
- Tests: `tests/Gerris.Languages.Tests/Lsp/Results/` (`LspPositionConversionTests`, `CompletionResultsTests`, `HoverResultsTests`, `SignatureHelpResultsTests`, `LocationResultsTests`, `SymbolResultsTests`, `DiagnosticResultsTests`, helper `ResultTestJson`). Cover success paths, malformed-item drops, limits, and `ProviderFailure` cases.

Notes and deviations:
- `[INFERENCE]`: a `publishDiagnostics` diagnostic without `severity` defaults to 1 (Error). The 3.17 spec leaves severity optional but does not name this default. Out-of-range severity drops the diagnostic.
- `code` is stored as text whether the server sends an integer or a string.
- `DiagnosticResults.TryRelated` drops malformed related-information entries without adding them to `DroppedItems`. The diagnostic is kept; the drop is not counted. This is a known gap.
- Markup escaping applies only to markdown output; a plain-only value is not escaped.
- `[INFERENCE]`: the `Validation required` line above is written from the slice brief, not copied from the TODO task text.
- A `file:` URI whose path is invalid becomes an external document (`FilePath` null), not an error.
- A WorkspaceSymbol `location` of `{ uri }` keeps its document with a null `Range`. The spec allows the omission; no range is invented.
- Completion `data` is stored as a deep copy. Its size is not separately bounded; it is part of an item that the 5000-item and message-size bounds already cover.

Targeted filter: `FullyQualifiedName~Gerris.Languages.Tests.Lsp.Results`
Platform scope: pure logic; no platform-specific paths are asserted except where marked `[OSCondition(OperatingSystems.OSX)]`.

## Platform checks not run

- Windows x64/ARM64: not run on this machine.
- No real language server was used; all results are in-repo JSON fixtures.
