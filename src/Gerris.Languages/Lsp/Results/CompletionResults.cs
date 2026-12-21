using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// An InsertReplaceEdit or a TextEdit range (LSP 3.17). <see cref="ReplaceRange"/> is set only for InsertReplaceEdit,
/// where <see cref="Range"/> is its <c>insert</c> range.
/// </summary>
internal sealed record LspEditRange(LspRange Range, LspRange? ReplaceRange);

/// <summary>A text edit with its new text (LSP 3.17 <c>TextEdit</c> or <c>InsertReplaceEdit</c>).</summary>
internal sealed record LspTextEdit(string NewText, LspEditRange Edit);

/// <summary>
/// A normalized completion item. <see cref="InsertText"/> is the text that is inserted: the new text of the edit when
/// one applies, else <c>insertText</c>, else <c>label</c>. <see cref="IsSnippet"/> is true for snippet syntax
/// (<c>insertTextFormat</c> 2). <see cref="Data"/> is a deep copy of the server's <c>data</c>, passed back unchanged on
/// <c>completionItem/resolve</c>. <see cref="Preselect"/>, <see cref="CommitCharacters"/>, <see cref="Deprecated"/> and
/// <see cref="Tags"/> are as the server sent them (LSP 3.17 CompletionItem), defaulting to false and empty.
/// </summary>
internal sealed record CompletionItemResult(
    string Label,
    int? Kind,
    string? Detail,
    LspMarkup? Documentation,
    string InsertText,
    bool IsSnippet,
    LspTextEdit? TextEdit,
    IReadOnlyList<LspTextEdit> AdditionalTextEdits,
    string? FilterText,
    string? SortText,
    bool Preselect,
    IReadOnlyList<string> CommitCharacters,
    bool Deprecated,
    IReadOnlyList<int> Tags,
    JsonElement? Data,
    JsonElement Raw);

/// <summary>A normalized completion list. <see cref="DroppedItems"/> counts malformed or over-limit items.</summary>
internal sealed record CompletionResult(IReadOnlyList<CompletionItemResult> Items, bool IsIncomplete, int DroppedItems);

/// <summary>
/// Normalizes <c>textDocument/completion</c> results (LSP 3.17 §3.15). Accepts null, a CompletionItem array, or a
/// CompletionList with <c>items</c>, <c>isIncomplete</c> and <c>itemDefaults</c>.
/// </summary>
internal static class CompletionResults
{
    private const int PlainTextFormat = 1;
    private const int SnippetFormat = 2;

    /// <summary>
    /// Normalizes a result. An item with a malformed field, or with more than <see cref="LspLimits.AdditionalTextEdits"/>
    /// additional edits, is dropped and counted. A malformed list or <c>itemDefaults</c> returns a failure with
    /// <see cref="ErrorCodes.ProviderFailure"/>.
    /// </summary>
    public static OperationResult<CompletionResult> Normalize(JsonElement result)
    {
        switch (result.ValueKind)
        {
            case JsonValueKind.Null:
                return OperationResult<CompletionResult>.Success(new CompletionResult([], false, 0));
            case JsonValueKind.Array:
                return OperationResult<CompletionResult>.Success(ReadList(result, new ItemDefaults(null, PlainTextFormat), false));
            case JsonValueKind.Object:
                break;
            default:
                return LspJson.Malformed<CompletionResult>("Completion");
        }

        if (!LspJson.TryGet(result, "items", out var items) || items.ValueKind != JsonValueKind.Array ||
            !LspJson.TryOptionalValue(result, "isIncomplete", LspJson.TryBool, out bool? incomplete))
        {
            return LspJson.Malformed<CompletionResult>("Completion");
        }

        var defaults = new ItemDefaults(null, PlainTextFormat);
        if (LspJson.TryGet(result, "itemDefaults", out var itemDefaults) && !TryItemDefaults(itemDefaults, out defaults))
        {
            return LspJson.Malformed<CompletionResult>("Completion");
        }

        return OperationResult<CompletionResult>.Success(ReadList(items, defaults, incomplete ?? false));
    }

    /// <summary>Reads an InsertReplaceEdit (<c>insert</c> and <c>replace</c>) or a TextEdit (<c>range</c>).</summary>
    public static bool TryEditRange(JsonElement element, out LspEditRange editRange)
    {
        editRange = default!;
        if (element.ValueKind == JsonValueKind.Object && LspJson.TryGet(element, "insert", out _))
        {
            if (!LspJson.TryRequired(element, "insert", LspJson.TryRange, out LspRange insert) ||
                !LspJson.TryRequired(element, "replace", LspJson.TryRange, out LspRange replace))
            {
                return false;
            }

            editRange = new LspEditRange(insert, replace);
            return true;
        }

        if (!LspJson.TryRange(element, out var range))
        {
            return false;
        }

        editRange = new LspEditRange(range, null);
        return true;
    }

    /// <summary>
    /// Reads a completion <c>textEdit</c> (LSP 3.17 <c>TextEdit | InsertReplaceEdit</c>). An <c>insert</c> member means
    /// InsertReplaceEdit; otherwise a <c>range</c> member is required.
    /// </summary>
    public static bool TryTextEdit(JsonElement element, out LspTextEdit edit)
    {
        edit = default!;
        if (!LspJson.TryRequired(element, "newText", LspJson.TryString, out string newText))
        {
            return false;
        }

        if (LspJson.TryGet(element, "insert", out _))
        {
            if (!LspJson.TryRequired(element, "insert", LspJson.TryRange, out LspRange insert) ||
                !LspJson.TryRequired(element, "replace", LspJson.TryRange, out LspRange replace))
            {
                return false;
            }

            edit = new LspTextEdit(newText, new LspEditRange(insert, replace));
            return true;
        }

        if (!LspJson.TryRequired(element, "range", LspJson.TryRange, out LspRange range))
        {
            return false;
        }

        edit = new LspTextEdit(newText, new LspEditRange(range, null));
        return true;
    }

    private static CompletionResult ReadList(JsonElement items, ItemDefaults defaults, bool isIncomplete)
    {
        int dropped = 0;
        var list = LspJson.ReadItems<CompletionItemResult>(
            items,
            (JsonElement element, out CompletionItemResult item) => TryItem(element, defaults, out item),
            LspLimits.CompletionItems,
            ref dropped);
        return new CompletionResult(list, isIncomplete, dropped);
    }

    /// <summary>
    /// Normalizes one CompletionItem, the response to <c>completionItem/resolve</c> (LSP 3.17 §3.15). No list defaults
    /// apply. A malformed item fails with <see cref="ErrorCodes.ProviderFailure"/>.
    /// </summary>
    public static OperationResult<CompletionItemResult> NormalizeItem(JsonElement item) =>
        TryItem(item, new ItemDefaults(null, PlainTextFormat), out var result)
            ? OperationResult<CompletionItemResult>.Success(result)
            : LspJson.Malformed<CompletionItemResult>("CompletionItem");

    private static bool TryItemDefaults(JsonElement element, out ItemDefaults defaults)
    {
        defaults = default!;
        if (element.ValueKind != JsonValueKind.Object ||
            !LspJson.TryOptional(element, "editRange", TryEditRange, out LspEditRange? editRange) ||
            !LspJson.TryOptionalValue(element, "insertTextFormat", LspJson.TryUInt, out int? format))
        {
            return false;
        }

        int insertTextFormat = format ?? PlainTextFormat;
        if (insertTextFormat is not (PlainTextFormat or SnippetFormat))
        {
            return false;
        }

        defaults = new ItemDefaults(editRange, insertTextFormat);
        return true;
    }

    private static bool TryItem(JsonElement element, ItemDefaults defaults, out CompletionItemResult item)
    {
        item = default!;
        if (!LspJson.TryRequired(element, "label", LspJson.TryString, out string label) ||
            !LspJson.TryOptionalValue(element, "kind", LspJson.TryUInt, out int? kind) ||
            !LspJson.TryOptional(element, "detail", LspJson.TryString, out string? detail) ||
            !LspJson.TryOptionalValue(element, "documentation", LspMarkup.TryDocumentation, out MarkupSegment? documentation) ||
            !LspJson.TryOptional(element, "filterText", LspJson.TryString, out string? filterText) ||
            !LspJson.TryOptional(element, "sortText", LspJson.TryString, out string? sortText) ||
            !LspJson.TryOptional(element, "insertText", LspJson.TryString, out string? insertText) ||
            !LspJson.TryOptionalValue(element, "insertTextFormat", LspJson.TryUInt, out int? format) ||
            !LspJson.TryOptional(element, "textEdit", TryTextEdit, out LspTextEdit? textEdit) ||
            !LspJson.TryOptional(element, "textEditText", LspJson.TryString, out string? textEditText) ||
            !LspJson.TryOptionalValue(element, "preselect", LspJson.TryBool, out bool? preselect) ||
            !LspJson.TryOptionalValue(element, "deprecated", LspJson.TryBool, out bool? deprecated) ||
            !LspJson.TryOptionalValue(element, "data", TryClone, out JsonElement? data))
        {
            return false;
        }

        IReadOnlyList<string> commitCharacters = [];
        if (LspJson.TryGet(element, "commitCharacters", out var commits))
        {
            if (!LspJson.TryArray<string>(commits, LspJson.TryString, LspLimits.CommitCharacters, out List<string> parsedCommits))
            {
                return false;
            }

            commitCharacters = parsedCommits;
        }

        IReadOnlyList<int> tags = [];
        if (LspJson.TryGet(element, "tags", out var tagArray))
        {
            if (!LspJson.TryArray<int>(tagArray, LspJson.TryUInt, LspLimits.CompletionTags, out List<int> parsedTags))
            {
                return false;
            }

            tags = parsedTags;
        }

        int insertTextFormat = format ?? defaults.InsertTextFormat;
        if (insertTextFormat is not (PlainTextFormat or SnippetFormat))
        {
            return false;
        }

        var additional = new List<LspTextEdit>();
        if (LspJson.TryGet(element, "additionalTextEdits", out var extra))
        {
            if (extra.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            // Any dropped edit drops the item: a partial edit set would apply a different change than the server sent.
            int dropped = 0;
            additional = LspJson.ReadItems<LspTextEdit>(extra, TryTextEdit, LspLimits.AdditionalTextEdits, ref dropped);
            if (dropped > 0)
            {
                return false;
            }
        }

        LspTextEdit? edit = textEdit;
        string insert;
        if (textEdit is { } given)
        {
            insert = given.NewText;
        }
        else if (defaults.EditRange is { } defaultRange)
        {
            insert = textEditText ?? insertText ?? label;
            edit = new LspTextEdit(insert, defaultRange);
        }
        else
        {
            insert = insertText ?? label;
        }

        item = new CompletionItemResult(
            label,
            kind,
            detail,
            documentation is { } segment ? LspMarkup.Render([segment]) : null,
            insert,
            insertTextFormat == SnippetFormat,
            edit,
            additional,
            filterText,
            sortText,
            preselect ?? false,
            commitCharacters,
            deprecated ?? false,
            tags,
            data,
            element.Clone());
        return true;
    }

    private static bool TryClone(JsonElement element, out JsonElement value)
    {
        value = element.Clone();
        return true;
    }

    private sealed record ItemDefaults(LspEditRange? EditRange, int InsertTextFormat);
}
