using System.Text.Json;
using Gerris.Core.Results;

namespace Gerris.Languages.Lsp.Results;

/// <summary>
/// One document or workspace symbol. A DocumentSymbol (LSP 3.17 §3.15) has <see cref="Range"/> and
/// <see cref="SelectionRange"/> and may have <see cref="Children"/>. A SymbolInformation or WorkspaceSymbol has
/// <see cref="Document"/> and no children; its <see cref="Range"/> is null when the server sent only a <c>uri</c>
/// (a WorkspaceSymbol may omit the range, §3.17). Fields that the form does not carry are null.
/// </summary>
internal sealed record SymbolNode(
    string Name,
    int Kind,
    string? ContainerName,
    LspDocumentUri? Document,
    LspRange? Range,
    LspRange? SelectionRange,
    IReadOnlyList<SymbolNode> Children);

/// <summary>A normalized symbol result. <see cref="DroppedItems"/> counts malformed, over-limit and too-deep entries.</summary>
internal sealed record SymbolResult(IReadOnlyList<SymbolNode> Symbols, int DroppedItems);

/// <summary>
/// Normalizes <c>textDocument/documentSymbol</c> and <c>workspace/symbol</c> results (LSP 3.17 §3.15 and §3.6).
/// An entry with a <c>location</c> member is a SymbolInformation or WorkspaceSymbol. Otherwise a <c>range</c> member
/// makes it a DocumentSymbol. The node budget is shared across the whole hierarchy.
/// </summary>
internal static class SymbolResults
{
    /// <summary>
    /// Normalizes a result. Null gives an empty list. A top-level value that is not an array returns a failure with
    /// <see cref="ErrorCodes.ProviderFailure"/>. A malformed entry is dropped with its children.
    /// </summary>
    public static OperationResult<SymbolResult> Normalize(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Null)
        {
            return OperationResult<SymbolResult>.Success(new SymbolResult([], 0));
        }

        if (result.ValueKind != JsonValueKind.Array)
        {
            return LspJson.Malformed<SymbolResult>("Symbol");
        }

        var budget = new Budget();
        var symbols = ReadSiblings(result, depth: 0, budget);
        return OperationResult<SymbolResult>.Success(new SymbolResult(symbols, budget.Dropped));
    }

    private static List<SymbolNode> ReadSiblings(JsonElement array, int depth, Budget budget)
    {
        var nodes = new List<SymbolNode>();
        foreach (var element in array.EnumerateArray())
        {
            if (budget.Remaining == 0)
            {
                budget.Dropped++;
                continue;
            }

            if (depth >= LspLimits.SymbolDepth || !TryNode(element, depth, budget, out var node))
            {
                budget.Dropped++;
                continue;
            }

            budget.Remaining--;
            nodes.Add(node);
        }

        return nodes;
    }

    private static bool TryNode(JsonElement element, int depth, Budget budget, out SymbolNode node)
    {
        node = default!;
        if (element.ValueKind != JsonValueKind.Object ||
            !LspJson.TryRequired(element, "name", LspJson.TryString, out string name) ||
            !LspJson.TryRequired(element, "kind", LspJson.TryUInt, out int kind) ||
            !LspJson.TryOptional(element, "containerName", LspJson.TryString, out string? container))
        {
            return false;
        }

        if (LspJson.TryGet(element, "location", out var location))
        {
            if (!TryLocationForm(location, out var document, out var locationRange))
            {
                return false;
            }

            node = new SymbolNode(name, kind, container, document, locationRange, null, []);
            return true;
        }

        if (!LspJson.TryRequired(element, "range", LspJson.TryRange, out LspRange range) ||
            !LspJson.TryRequired(element, "selectionRange", LspJson.TryRange, out LspRange selection))
        {
            return false;
        }

        var children = new List<SymbolNode>();
        if (LspJson.TryGet(element, "children", out var child))
        {
            if (child.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            children = ReadSiblings(child, depth + 1, budget);
        }

        node = new SymbolNode(name, kind, container, null, range, selection, children);
        return true;
    }

    /// <summary>Reads a SymbolInformation or WorkspaceSymbol <c>location</c>: <c>uri</c> is required, <c>range</c> is optional.</summary>
    private static bool TryLocationForm(JsonElement location, out LspDocumentUri document, out LspRange? range)
    {
        document = default!;
        range = null;
        return LspJson.TryRequired(location, "uri", LocationResults.TryDocumentUri, out document) &&
               LspJson.TryOptionalValue(location, "range", LspJson.TryRange, out range);
    }

    private sealed class Budget
    {
        public int Remaining { get; set; } = LspLimits.SymbolNodes;

        public int Dropped { get; set; }
    }
}
