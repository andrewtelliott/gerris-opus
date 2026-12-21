using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Features;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp;

/// <summary>The severity of a diagnostic. LSP 1 to 4 map to Error, Warning, Information and Hint.</summary>
public enum DiagnosticSeverity
{
    Error,
    Warning,
    Information,
    Hint,
}

/// <summary>
/// A diagnostic, in offsets of the document it was parsed for. <see cref="Range"/> is clamped to the document, and the
/// diagnostics whose range cannot be mapped are left out of the list.
/// </summary>
public sealed record DiagnosticEntry(DiagnosticSeverity Severity, string Message, TextRange Range);

/// <summary>Hover text for an offset in the document of <see cref="Version"/>.</summary>
public sealed record HoverInfo(long Version, string Text, bool IsMarkdown);

/// <summary>
/// The active signature. <see cref="ActiveParameter"/> is a range in <see cref="Label"/>, and is empty when the server
/// reports no active parameter.
/// </summary>
public sealed record SignatureInfo(long Version, string Label, TextRange ActiveParameter);

/// <summary>One completion item as the editor shows it. <see cref="InsertText"/> is the text before snippet expansion.</summary>
public sealed record CompletionEntry(string Label, string? Detail, string InsertText, bool IsSnippet, IReadOnlyList<string> CommitCharacters);

/// <summary>The result of applying a completion: the caret and the snippet placeholders in the new text.</summary>
public sealed record AppliedCompletion(long Version, int CaretOffset, IReadOnlyList<TextRange> Placeholders);

/// <summary>The location requests a caller can make at a caret: definition, declaration, implementation, type definition and references.</summary>
public enum NavigationKind
{
    Definition,
    Declaration,
    Implementation,
    TypeDefinition,
    References,
}

/// <summary>
/// A zero-based line and a zero-based UTF-16 column, the unit the edit tools use, and the UTF-16 <see cref="Offset"/> from
/// the start of the document when it is known. <see cref="CharacterUnknown"/> is set when the position's column could not be
/// converted (the file was unreadable): the line is then exact, the character is 0 and the offset is null.
/// </summary>
public readonly record struct SourcePosition(int Line, int Character, int? Offset = null, bool CharacterUnknown = false);

/// <summary>
/// A location a server reported. <see cref="Path"/> is the path relative to the workspace root when the target is a file
/// inside it; <see cref="Uri"/> always carries the server's URI. <see cref="IsExternal"/> is true when the target is outside
/// the workspace (a non-file URI or a file elsewhere): it is reported, never opened.
/// </summary>
public sealed record NavigationLocation(string Uri, string? Path, bool IsExternal, SourcePosition Start, SourcePosition End);

/// <summary>The locations of one request, at the document's <see cref="Version"/>. <see cref="DroppedItems"/> counts entries the server sent that could not be read.</summary>
public sealed record NavigationList(long Version, IReadOnlyList<NavigationLocation> Locations, int DroppedItems);

/// <summary>
/// One symbol of a symbol request. <see cref="Path"/> is the workspace-relative file for a symbol inside the root, null
/// otherwise; <see cref="IsExternal"/> is set when the location is outside the root or cannot be located. <see cref="Start"/>
/// and <see cref="End"/> are the raw LSP range, null when the server's form carries none.
/// </summary>
public sealed record SymbolItem(string Name, int Kind, string? ContainerName, string? Path, bool IsExternal, int Depth, SourcePosition? Start, SourcePosition? End);

/// <summary>The symbols of one request, at the document's <see cref="Version"/>. <see cref="DroppedItems"/> counts entries the server sent that could not be read.</summary>
public sealed record SymbolList(long Version, IReadOnlyList<SymbolItem> Items, int DroppedItems);

/// <summary>A diagnostic the server published for a document. <see cref="Start"/> and <see cref="End"/> are UTF-16 positions.</summary>
public sealed record ServerDiagnostic(DiagnosticSeverity Severity, string Message, string? Code, string? Source, SourcePosition Start, SourcePosition End);

/// <summary>
/// A completion list for the document version it was parsed for. <see cref="Entries"/>[i] is the item that
/// <see cref="LanguageFeatures.ApplyCompletion"/> applies for index i. It applies only while the document is still at
/// <see cref="Version"/>.
/// </summary>
public sealed class CompletionList
{
    internal CompletionList(CompletionOutcome outcome, int replaceStart, IReadOnlyList<CompletionEntry> entries)
    {
        Outcome = outcome;
        ReplaceStart = replaceStart;
        Entries = entries;
    }

    internal CompletionOutcome Outcome { get; }

    /// <summary>The document version the list was computed for.</summary>
    public long Version => Outcome.Version.Value;

    /// <summary>The offset the list was requested at.</summary>
    public int CaretOffset => Outcome.CaretOffset;

    /// <summary>The offset where the replaced word begins. The text from here to the caret is the filter.</summary>
    public int ReplaceStart { get; }

    /// <summary>True when the server asks for a re-request as the user keeps typing.</summary>
    public bool IsIncomplete => Outcome.Result.IsIncomplete;

    /// <summary>The items, in the order the server sent them.</summary>
    public IReadOnlyList<CompletionEntry> Entries { get; }
}

/// <summary>
/// The language features as the editor and the MCP tools use them. Each <c>Parse</c> method reads the JSON result of
/// the matching LSP request, normalized against <paramref name="document"/>, and the results carry the version to check
/// on use. Malformed input fails with <see cref="ErrorCodes.InvalidArgument"/>.
/// </summary>
public static class LanguageFeatures
{
    /// <summary>
    /// Parses a <c>textDocument/completion</c> result requested at <paramref name="offset"/>. Applying an entry adds its
    /// <c>additionalTextEdits</c> to the same batch.
    /// </summary>
    public static OperationResult<CompletionList> ParseCompletion(Document document, int offset, PositionEncoding encoding, JsonElement result)
    {
        ArgumentNullException.ThrowIfNull(document);
        var normalized = CompletionResults.Normalize(result);
        if (!normalized.IsSuccess)
        {
            return normalized.Error!;
        }

        var outcome = new CompletionOutcome(document.Version, document.Snapshot, offset, encoding, normalized.Value!);
        return OperationResult<CompletionList>.Success(FromOutcome(outcome));
    }

    /// <summary>
    /// Requests completions from a running session at the document's current version. The list is valid only at that version.
    /// </summary>
    public static async Task<OperationResult<CompletionList>> CompleteAsync(LanguageServerSession session, Document document, AbsolutePath path, int offset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var outcome = await CompletionFeature.RequestAsync(client.Value!, document, path, offset, CompletionTriggerKind.Invoked, null, cancellationToken).ConfigureAwait(false);
        return outcome.IsSuccess ? OperationResult<CompletionList>.Success(FromOutcome(outcome.Value!)) : outcome.Error!;
    }

    /// <summary>Requests hover information from a running session at the document's current version.</summary>
    public static async Task<OperationResult<HoverInfo?>> HoverAsync(LanguageServerSession session, Document document, AbsolutePath path, int offset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var hover = await HoverFeature.RequestAsync(client.Value!, document, path, offset, cancellationToken).ConfigureAwait(false);
        return hover.IsSuccess ? OperationResult<HoverInfo?>.Success(HoverOf(document.Version.Value, hover.Value!)) : hover.Error!;
    }

    /// <summary>
    /// Requests the locations of <paramref name="kind"/> at <paramref name="offset"/> from a running session, at the document's
    /// current version. <paramref name="root"/> decides which targets are inside the workspace. An unsupported request fails
    /// with the provider's error, so a caller can tell "no result" from "server does not do this".
    /// </summary>
    public static async Task<OperationResult<NavigationList>> LocateAsync(LanguageServerSession session, Document document, AbsolutePath path, int offset, NavigationKind kind, WorkspaceRoot root, bool includeDeclaration = false, Func<AbsolutePath, TextSnapshot?>? openSnapshot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);
        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var locations = await LocationFeature.RequestAsync(client.Value!, document, path, offset, ToLocationKind(kind), root, includeDeclaration, cancellationToken).ConfigureAwait(false);
        if (!locations.IsSuccess)
        {
            return locations.Error!;
        }

        var positions = new UnitPositions(document, path, client.Value!.Capabilities?.PositionEncoding ?? PositionEncoding.Utf16, openSnapshot);
        var items = new List<NavigationLocation>(locations.Value!.Items.Count);
        foreach (var item in locations.Value.Items)
        {
            items.Add(NavigationOf(item, root, positions));
        }

        return OperationResult<NavigationList>.Success(new NavigationList(document.Version.Value, items, locations.Value.DroppedItems));
    }

    private static LocationKind ToLocationKind(NavigationKind kind) => kind switch
    {
        NavigationKind.Definition => LocationKind.Definition,
        NavigationKind.Declaration => LocationKind.Declaration,
        NavigationKind.Implementation => LocationKind.Implementation,
        NavigationKind.TypeDefinition => LocationKind.TypeDefinition,
        _ => LocationKind.References,
    };

    private static NavigationLocation NavigationOf(FeatureLocation item, WorkspaceRoot root, UnitPositions positions)
    {
        var location = item.Location;
        string? relative = null;
        if (!item.IsExternal && location.Target.FilePath is { } file && file.TryGetRelativeTo(root.Path, root.Rules, out var inside))
        {
            relative = inside.Value;
        }

        var (start, end) = positions.Range(location.Target.FilePath, location.Range);
        return new NavigationLocation(location.Target.Uri.ToString(), relative, item.IsExternal, start, end);
    }

    /// <summary>Requests the symbols of a document from a running session at the document's current version.</summary>
    public static async Task<OperationResult<SymbolList>> DocumentSymbolsAsync(LanguageServerSession session, Document document, AbsolutePath path, WorkspaceRoot root, Func<AbsolutePath, TextSnapshot?>? openSnapshot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);
        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var set = await SymbolFeature.DocumentSymbolsAsync(client.Value!, document, path, root, cancellationToken).ConfigureAwait(false);
        var positions = new UnitPositions(document, path, client.Value!.Capabilities?.PositionEncoding ?? PositionEncoding.Utf16, openSnapshot);
        return set.IsSuccess ? OperationResult<SymbolList>.Success(SymbolListOf(set.Value!, document.Version.Value, root, path, positions)) : set.Error!;
    }

    /// <summary>
    /// Searches the workspace symbols of a running session for <paramref name="query"/>, at the document's current
    /// version. The session is the one that serves <paramref name="document"/>; a query over <see cref="SymbolFeature.MaxQueryLength"/> fails before anything is sent.
    /// </summary>
    public static async Task<OperationResult<SymbolList>> WorkspaceSymbolsAsync(LanguageServerSession session, Document document, AbsolutePath path, WorkspaceRoot root, string query, Func<AbsolutePath, TextSnapshot?>? openSnapshot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(root);
        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var set = await SymbolFeature.WorkspaceSymbolsAsync(client.Value!, root, query, cancellationToken).ConfigureAwait(false);
        var positions = new UnitPositions(document, path, client.Value!.Capabilities?.PositionEncoding ?? PositionEncoding.Utf16, openSnapshot);
        return set.IsSuccess ? OperationResult<SymbolList>.Success(SymbolListOf(set.Value!, document.Version.Value, root, null, positions)) : set.Error!;
    }

    /// <summary>
    /// The diagnostics the server last published for <paramref name="path"/>, with positions in UTF-16 columns of the
    /// document's current text. Empty without a running server: nothing is published before one starts, so this never starts one.
    /// </summary>
    public static async Task<OperationResult<IReadOnlyList<ServerDiagnostic>>> DiagnosticsAsync(LanguageServerSession session, Document document, AbsolutePath path, Func<AbsolutePath, TextSnapshot?>? openSnapshot = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        if (!session.IsRunning)
        {
            return OperationResult<IReadOnlyList<ServerDiagnostic>>.Success([]);
        }

        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var published = session.DiagnosticsFor(path);
        var positions = new UnitPositions(document, path, client.Value!.Capabilities?.PositionEncoding ?? PositionEncoding.Utf16, openSnapshot);
        var items = new List<ServerDiagnostic>(published.Count);
        foreach (var diagnostic in published)
        {
            var (start, end) = positions.Range(path, diagnostic.Range);
            items.Add(new ServerDiagnostic(ToSeverity(diagnostic.Severity), diagnostic.Message, diagnostic.Code, diagnostic.Source, start, end));
        }

        return OperationResult<IReadOnlyList<ServerDiagnostic>>.Success(items);
    }

    private static SymbolList SymbolListOf(SymbolSet set, long version, WorkspaceRoot root, AbsolutePath? documentPath, UnitPositions positions)
    {
        var items = new List<SymbolItem>(set.Items.Count);
        foreach (var entry in set.Items)
        {
            items.Add(SymbolOf(entry, root, documentPath, positions));
        }

        return new SymbolList(version, items, set.DroppedItems);
    }

    private static SymbolItem SymbolOf(SymbolEntry entry, WorkspaceRoot root, AbsolutePath? documentPath, UnitPositions positions)
    {
        var file = entry.Document?.FilePath ?? documentPath;
        string? relative = null;
        if (!entry.IsExternal && file is { } inside && inside.TryGetRelativeTo(root.Path, root.Rules, out var path))
        {
            relative = path.Value;
        }

        SourcePosition? start = null;
        SourcePosition? end = null;
        if (entry.Range is { } range)
        {
            var (from, to) = positions.Range(file, range);
            start = from;
            end = to;
        }

        return new SymbolItem(entry.Name, entry.Kind, entry.ContainerName, relative, entry.IsExternal, entry.Depth, start, end);
    }

    /// <summary>Requests signature help from a running session at the document's current version.</summary>
    public static async Task<OperationResult<SignatureInfo?>> SignatureHelpAsync(LanguageServerSession session, Document document, AbsolutePath path, int offset, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        var client = await session.ReadyAsync(document, path, cancellationToken).ConfigureAwait(false);
        if (!client.IsSuccess)
        {
            return client.Error!;
        }

        var help = await SignatureHelpFeature.RequestAsync(client.Value!, document, path, offset, SignatureTriggerKind.Invoked, null, cancellationToken).ConfigureAwait(false);
        return help.IsSuccess ? OperationResult<SignatureInfo?>.Success(SignatureOf(document.Version.Value, help.Value!)) : help.Error!;
    }

    private static CompletionList FromOutcome(CompletionOutcome outcome)
    {
        var items = outcome.Result.Items;
        var entries = new CompletionEntry[items.Count];
        for (var i = 0; i < entries.Length; i++)
        {
            var item = items[i];
            entries[i] = new CompletionEntry(item.Label, item.Detail, item.InsertText, item.IsSnippet, item.CommitCharacters);
        }

        var replaceStart = CompletionApplication.WordStart(outcome.Snapshot, outcome.CaretOffset);
        return new CompletionList(outcome, replaceStart, entries);
    }

    private static HoverInfo? HoverOf(long version, HoverResult? hover) =>
        hover is null ? null : new HoverInfo(version, hover.Contents.Text, hover.Contents.IsMarkdown);

    private static SignatureInfo? SignatureOf(long version, SignatureHelpResult? help)
    {
        if (help is null || help.Signatures.Count == 0)
        {
            return null;
        }

        var signature = help.Signatures[help.ActiveSignature];
        var parameter = help.ActiveParameter is int index && index < signature.Parameters.Count
            ? signature.Parameters[index].LabelRange
            : null;
        return new SignatureInfo(version, signature.Label, parameter ?? TextRange.Caret(0));
    }

    /// <summary>
    /// Accepts entry <paramref name="index"/> of a list that the document has moved past. Only a plain, single-line entry
    /// with no additional edits can be taken from it: it replaces the word from the list's start to <paramref name="caret"/>.
    /// Any other entry fails with <see cref="ErrorCodes.StaleVersion"/> and the document is unchanged; request the list again.
    /// </summary>
    public static OperationResult<AppliedCompletion> ApplyStaleCompletion(Document document, CompletionList list, int index, int caret)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(list);
        if ((uint)index >= (uint)list.Entries.Count)
        {
            return OperationResult<AppliedCompletion>.Failure(ErrorCodes.InvalidArgument, "Completion index is out of range.");
        }

        var item = list.Outcome.Result.Items[index];
        var plain = !item.IsSnippet && item.AdditionalTextEdits.Count == 0 && item.InsertText.IndexOfAny(['\r', '\n']) < 0;
        if (!plain || caret < list.ReplaceStart)
        {
            return OperationResult<AppliedCompletion>.Failure(ErrorCodes.StaleVersion, "The completion list is behind the document; request it again.");
        }

        var edit = new TextEdit(TextRange.FromBounds(list.ReplaceStart, caret), item.InsertText);
        var change = document.ApplyEdits(document.Version, [edit]);
        if (!change.IsSuccess)
        {
            return change.Error!;
        }

        var caretOffset = list.ReplaceStart + item.InsertText.Length;
        return OperationResult<AppliedCompletion>.Success(new AppliedCompletion(change.Value!.NewVersion.Value, caretOffset, []));
    }

    /// <summary>
    /// Applies entry <paramref name="index"/> of <paramref name="list"/> to <paramref name="document"/>: the main edit and
    /// the additional edits form one batch, one version check and one undo step. It fails with
    /// <see cref="ErrorCodes.StaleVersion"/> when the document has changed since the list was parsed.
    /// </summary>
    public static OperationResult<AppliedCompletion> ApplyCompletion(Document document, CompletionList list, int index)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(list);
        if ((uint)index >= (uint)list.Entries.Count)
        {
            return OperationResult<AppliedCompletion>.Failure(ErrorCodes.InvalidArgument, "Completion index is out of range.");
        }

        var item = list.Outcome.Result.Items[index];
        var applied = CompletionApplication.Apply(document, list.Outcome, item, CompletionInsertMode.Insert);
        if (!applied.IsSuccess)
        {
            return applied.Error!;
        }

        return OperationResult<AppliedCompletion>.Success(new AppliedCompletion(
            applied.Value!.Change.NewVersion.Value, applied.Value.CaretOffset, applied.Value.Placeholders));
    }

    /// <summary>Parses a <c>textDocument/hover</c> result. A null result is a null <see cref="HoverInfo"/>, not an error.</summary>
    public static OperationResult<HoverInfo?> ParseHover(Document document, JsonElement result)
    {
        ArgumentNullException.ThrowIfNull(document);
        var normalized = HoverResults.Normalize(result);
        if (!normalized.IsSuccess)
        {
            return normalized.Error!;
        }

        return OperationResult<HoverInfo?>.Success(HoverOf(document.Version.Value, normalized.Value));
    }

    /// <summary>Parses a <c>textDocument/signatureHelp</c> result. A null result is a null <see cref="SignatureInfo"/>.</summary>
    public static OperationResult<SignatureInfo?> ParseSignatureHelp(Document document, JsonElement result)
    {
        ArgumentNullException.ThrowIfNull(document);
        var normalized = SignatureHelpResults.Normalize(result);
        if (!normalized.IsSuccess)
        {
            return normalized.Error!;
        }

        return OperationResult<SignatureInfo?>.Success(SignatureOf(document.Version.Value, normalized.Value));
    }

    /// <summary>
    /// Parses a <c>textDocument/publishDiagnostics</c> notification's params against the document's current text. The
    /// position encoding is the one negotiated at initialize.
    /// </summary>
    public static OperationResult<IReadOnlyList<DiagnosticEntry>> ParseDiagnostics(Document document, PositionEncoding encoding, JsonElement parameters)
    {
        ArgumentNullException.ThrowIfNull(document);
        var normalized = DiagnosticResults.Normalize(parameters);
        if (!normalized.IsSuccess)
        {
            return normalized.Error!;
        }

        return OperationResult<IReadOnlyList<DiagnosticEntry>>.Success(EntriesOf(document.Snapshot, normalized.Value!.Diagnostics, encoding));
    }

    /// <summary>
    /// The diagnostics the session last published for <paramref name="path"/>, as ranges of <paramref name="document"/>.
    /// Empty when none; this never starts a server. A diagnostic whose range is no longer in the document is left out.
    /// </summary>
    public static IReadOnlyList<DiagnosticEntry> DiagnosticEntriesOf(LanguageServerSession session, Document document, AbsolutePath path)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(document);
        var positions = new UnitPositions(document, path, session.EncodingOf(path), openSnapshot: null);
        var snapshot = document.Snapshot;
        var entries = new List<DiagnosticEntry>();
        foreach (var diagnostic in session.DiagnosticsFor(path))
        {
            var (start, end) = positions.Range(path, diagnostic.Range);
            if (start.CharacterUnknown || end.CharacterUnknown
                || TextCoordinates.ToOffset(snapshot, new LinePosition(start.Line, start.Character), PositionEncoding.Utf16) is not { IsSuccess: true } startOffset
                || TextCoordinates.ToOffset(snapshot, new LinePosition(end.Line, end.Character), PositionEncoding.Utf16) is not { IsSuccess: true } endOffset
                || !TextRange.TryFromBounds(startOffset.Value, endOffset.Value, out var range))
            {
                continue;
            }

            entries.Add(new DiagnosticEntry(ToSeverity(diagnostic.Severity), diagnostic.Message, range));
        }

        return entries;
    }

    private static List<DiagnosticEntry> EntriesOf(TextSnapshot snapshot, IEnumerable<LspDiagnostic> diagnostics, PositionEncoding encoding)
    {
        var entries = new List<DiagnosticEntry>();
        foreach (var diagnostic in diagnostics)
        {
            var range = LspPositionConversion.ToTextRange(snapshot, diagnostic.Range, encoding);
            if (range.IsSuccess)
            {
                entries.Add(new DiagnosticEntry(ToSeverity(diagnostic.Severity), diagnostic.Message, range.Value));
            }
        }

        return entries;
    }

    private static DiagnosticSeverity ToSeverity(int severity) => severity switch
    {
        2 => DiagnosticSeverity.Warning,
        4 => DiagnosticSeverity.Hint,
        3 => DiagnosticSeverity.Information,
        _ => DiagnosticSeverity.Error,
    };
}
