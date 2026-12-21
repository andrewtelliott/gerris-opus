# Editor highlighting (running editor): G-086 (editor part), G-106, G-107, G-108, G-110

Validation required: UI test: C# keyword/string/comment brushes on visible lines; after typing `/*` following lines become comment; a theme change requests nothing new; a stale result is never shown; closing the tab while a parse runs is safe; HTML with `<script>`; a `.razor` with `@code`; a `.toml` through the TextMate fallback. Measure: median UI-thread time per keystroke in a 5,000-line C# file.

- `src/Gerris.Desktop/Editing/DocumentHighlighter.cs`: per open document. Tree-sitter path runs on `SyntaxSession` (one incremental parse per burst of edits; session is a constructor parameter), queries only the visible range on the pool, and merges HTML/Razor embedded regions from `EmbeddedRegionFinder` (their spans mapped back by region start). TextMate path tokenizes on the pool in 400-line chunks, caches line states, invalidates from the first edited line, and publishes per chunk. Same-version view requests change nothing. Results for an older version, or for a language replaced while running, are discarded. Previous spans are kept until new ones arrive; a language change clears TextMate spans. Files over the syntax size limit stay plain without error.
- `src/Gerris.Desktop/Editing/CodeEditor.cs`: optional `EditorHighlighting` constructor argument (parser, Tree-sitter highlighter, fallback). Null means plain. `Open` creates the highlighter and sets `Colorizer` spans; `CloseDocument` disposes it. Requests come from `DocumentMirror.Replayed` (UI thread), language changes, and `VisualLinesChanged` (skipped while the layout is invalid or a replay is running).
- `src/Gerris.Desktop/Editing/EditorSession.Indentation.cs`: `Language` raises `LanguageChanged`.
- `tests/Gerris.Desktop.Tests/EditorHighlightingTests.cs`: six UI tests, see below.
- `tests/Gerris.Desktop.Tests/EditorHarness.cs`: optional `EditorHighlighting` argument.

Tests (`tests/Gerris.Desktop.Tests/EditorHighlightingTests.cs`, headless, real `CodeEditor`):
- `CSharpVisibleLines_KeywordStringAndCommentArePainted`: keyword, String and Comment spans on line 0, and the keyword brush is painted.
- `TypingBlockCommentOpenerAtStart_ColoursLinesUpToCloserAsComment`: with a closing `*/` lower in the document, typing `/*` at the start makes the lines up to it Comment and the line after it not; deleting `/*` restores the Type span.
- `HtmlScriptElement_ItsCodeIsColoredWithTheJavaScriptGrammar`: `let` inside `<script>` is a Keyword span.
- `TomlDocument_IsColoredByTheTextMateFallback`: engine is TextMate and the string is a String span.
- `PlainDocument_HasNoSpans`, `CloseDocument_WhileParseRuns_ReleasesHighlighterAndDoesNotThrow`.

Targeted filter: `FullyQualifiedName~EditorHighlighting`

Measurement (throwaway test, deleted before commit; 5,000-line C# file, 60 keystrokes at the start of the file, `Stopwatch` around `Editor.Type`, median): 11.8 to 12.6 ms with highlighting, 15.5 ms without, across two runs on a shared machine. No measurable added cost; the cost is the editor's own typing path.

Known limits:
- An unterminated `/*` does not open a comment in the tree-sitter C# grammar (the `/*` is lexed as an operator). The comment is only opened by a closing `*/` lower down; this is the grammar's behaviour, not a highlighter bug.
- Injection covers only HTML `<script>`/`<style>` and Razor embedded regions; other embeddings are not highlighted.
- A `SetLanguage` runs `FallbackHighlighter.Select` on the UI thread.
- `TokenizeChunk` copies text with `snapshot.GetText(start, length)` per line.
- The theme-change requirement is covered by the existing `SyntaxColorizerTests.PaletteChange_PaintsNewBrushWithoutRequestingSpansAgain`, which counts only colorizer span requests.

Not covered by tests: the stale-result rule (checked by code path only), `.razor` with `@code`, and the C# theme/keyword check through `UiSession` at 5,000 lines.

Platform scope: Avalonia.Headless on macOS ARM64; Windows not run.
