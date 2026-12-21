using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>
/// One symbol, flattened from a hierarchy. <see cref="Depth"/> is 0 for a top-level symbol and counts the parents above
/// it. <see cref="Range"/> and <see cref="SelectionRange"/> are null where the server's form does not carry them.
/// <see cref="IsExternal"/> is true when the symbol's location is outside the workspace root or cannot be located (see
/// <see cref="SymbolFeature.WorkspaceSymbolsAsync"/>). The service never opens a location.
/// </summary>
internal sealed record SymbolEntry(
    string Name,
    int Kind,
    string? ContainerName,
    LspDocumentUri? Document,
    LspRange? Range,
    LspRange? SelectionRange,
    int Depth,
    bool IsExternal);

/// <summary>
/// The flattened symbols of one request, in depth-first server order. <see cref="DroppedItems"/> counts malformed,
/// over-limit and too-deep entries. <see cref="Page"/> is the only way to read them, so a large result is taken in
/// bounded slices.
/// </summary>
internal sealed record SymbolSet(IReadOnlyList<SymbolEntry> Items, int DroppedItems)
{
    /// <summary>Largest page <see cref="Page"/> returns.</summary>
    public const int MaxPageSize = 500;

    /// <summary>
    /// Returns <paramref name="count"/> symbols from <paramref name="offset"/>. A page past the end is empty. Fails with
    /// <see cref="ErrorCodes.InvalidArgument"/> for a negative offset or a count outside 1..<see cref="MaxPageSize"/>.
    /// </summary>
    public OperationResult<IReadOnlyList<SymbolEntry>> Page(int offset, int count)
    {
        if (offset < 0 || count < 1 || count > MaxPageSize)
        {
            return OperationResult<IReadOnlyList<SymbolEntry>>.Failure(
                ErrorCodes.InvalidArgument,
                "The page offset must not be negative and the page size must be 1 to 500.",
                new Dictionary<string, string> { ["reason"] = "invalid_page" });
        }

        return OperationResult<IReadOnlyList<SymbolEntry>>.Success(Items.Skip(offset).Take(count).ToList());
    }
}

/// <summary>
/// Document symbols (LSP 3.17 §3.15, <c>textDocument/documentSymbol</c>, gated on <c>documentSymbolProvider</c>) and
/// workspace symbol search (§3.6, <c>workspace/symbol</c>, gated on <c>workspaceSymbolProvider</c>). Both the flat
/// SymbolInformation form and the hierarchical DocumentSymbol form are accepted and flattened.
/// </summary>
internal static class SymbolFeature
{
    /// <summary>Largest query <see cref="WorkspaceSymbolsAsync"/> sends, in UTF-16 code units.</summary>
    public const int MaxQueryLength = 256;

    /// <summary>
    /// Requests the symbols of <paramref name="document"/>. A DocumentSymbol belongs to this file and is never external;
    /// a SymbolInformation entry carries its own location and is flagged by <paramref name="root"/>. The result is
    /// discarded with <see cref="ErrorCodes.StaleVersion"/> when the document changes before the response arrives.
    /// </summary>
    public static async Task<OperationResult<SymbolSet>> DocumentSymbolsAsync(
        LspClient client,
        Document document,
        AbsolutePath path,
        WorkspaceRoot root,
        CancellationToken cancellationToken = default)
    {
        var gate = LspFeatureRequests.Gate(client, "documentSymbolProvider");
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var response = await LspFeatureRequests.SendDocumentAsync(
            client,
            "textDocument/documentSymbol",
            document,
            document.Current,
            path,
            null,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        var symbols = SymbolResults.Normalize(response.Value.Result);
        if (!symbols.IsSuccess)
        {
            return symbols.Error!;
        }

        return OperationResult<SymbolSet>.Success(Flatten(symbols.Value, root, unlocatedIsExternal: false));
    }

    /// <summary>
    /// Searches the workspace for <paramref name="query"/> (<c>workspace/symbol</c>). A query longer than
    /// <see cref="MaxQueryLength"/> fails with <see cref="ErrorCodes.InvalidArgument"/> before anything is sent. A result
    /// with no usable location is flagged external, since it cannot be shown to be inside the workspace.
    /// </summary>
    public static async Task<OperationResult<SymbolSet>> WorkspaceSymbolsAsync(
        LspClient client,
        WorkspaceRoot root,
        string query,
        CancellationToken cancellationToken = default)
    {
        if (query.Length > MaxQueryLength)
        {
            return OperationResult<SymbolSet>.Failure(
                ErrorCodes.InvalidArgument,
                "The symbol query is too long.",
                new Dictionary<string, string> { ["reason"] = "query_too_long" });
        }

        var gate = LspFeatureRequests.Gate(client, "workspaceSymbolProvider");
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var parameters = LspFeatureRequests.Build(writer => writer.WriteString("query", query));
        var response = await client.RequestAsync("workspace/symbol", parameters, null, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        var symbols = SymbolResults.Normalize(response.Value);
        if (!symbols.IsSuccess)
        {
            return symbols.Error!;
        }

        return OperationResult<SymbolSet>.Success(Flatten(symbols.Value, root, unlocatedIsExternal: true));
    }

    private static SymbolSet Flatten(SymbolResult result, WorkspaceRoot root, bool unlocatedIsExternal)
    {
        var items = new List<SymbolEntry>();
        AddAll(items, result.Symbols, depth: 0, root, unlocatedIsExternal);
        return new SymbolSet(items, result.DroppedItems);
    }

    private static void AddAll(List<SymbolEntry> items, IReadOnlyList<SymbolNode> nodes, int depth, WorkspaceRoot root, bool unlocatedIsExternal)
    {
        foreach (var node in nodes)
        {
            bool external = node.Document is { } document
                ? LocationFeature.IsExternal(document, root)
                : unlocatedIsExternal;
            items.Add(new SymbolEntry(node.Name, node.Kind, node.ContainerName, node.Document, node.Range, node.SelectionRange, depth, external));
            AddAll(items, node.Children, depth + 1, root, unlocatedIsExternal);
        }
    }
}
