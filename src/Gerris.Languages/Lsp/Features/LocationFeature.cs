using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Lsp.Features;

/// <summary>The location requests (LSP 3.17 §3.6 and §3.15): definition, declaration, implementation, type definition and references.</summary>
internal enum LocationKind
{
    Definition,
    Declaration,
    Implementation,
    TypeDefinition,
    References,
}

/// <summary>
/// A normalized location. <see cref="IsExternal"/> is true when the target is not a file inside the workspace root
/// (a non-file URI or a file outside the root). The navigation policy is for the caller: an external location is
/// reported, never opened by this service.
/// </summary>
internal sealed record FeatureLocation(LspLocation Location, bool IsExternal);

/// <summary>
/// The normalized locations of one request. <see cref="DroppedItems"/> counts malformed or over-limit entries.
/// <see cref="Page"/> is the only way to read them, so a large result is taken in bounded slices.
/// </summary>
internal sealed record LocationSet(IReadOnlyList<FeatureLocation> Items, int DroppedItems)
{
    /// <summary>Largest page <see cref="Page"/> returns.</summary>
    public const int MaxPageSize = 500;

    /// <summary>
    /// Returns <paramref name="count"/> locations from <paramref name="offset"/>, in server order. A page past the end is
    /// empty. Fails with <see cref="ErrorCodes.InvalidArgument"/> for a negative offset or a count outside 1..<see cref="MaxPageSize"/>.
    /// </summary>
    public OperationResult<IReadOnlyList<FeatureLocation>> Page(int offset, int count)
    {
        if (offset < 0 || count < 1 || count > MaxPageSize)
        {
            return OperationResult<IReadOnlyList<FeatureLocation>>.Failure(
                ErrorCodes.InvalidArgument,
                "The page offset must not be negative and the page size must be 1 to 500.",
                new Dictionary<string, string> { ["reason"] = "invalid_page" });
        }

        return OperationResult<IReadOnlyList<FeatureLocation>>.Success(Items.Skip(offset).Take(count).ToList());
    }
}

/// <summary>
/// Location requests (LSP 3.17). Each is gated on its provider (<c>definitionProvider</c>, <c>declarationProvider</c>,
/// <c>implementationProvider</c>, <c>typeDefinitionProvider</c>, <c>referencesProvider</c>). For references,
/// <paramref name="includeDeclaration"/> is sent in <c>context</c>; the other kinds ignore it.
/// </summary>
internal static class LocationFeature
{
    /// <summary>Requests locations at <paramref name="offset"/> and normalizes them against <paramref name="root"/>.</summary>
    public static async Task<OperationResult<LocationSet>> RequestAsync(
        LspClient client,
        Document document,
        AbsolutePath path,
        int offset,
        LocationKind kind,
        WorkspaceRoot root,
        bool includeDeclaration = false,
        CancellationToken cancellationToken = default)
    {
        var (method, provider) = Describe(kind);
        var gate = LspFeatureRequests.Gate(client, provider);
        if (!gate.IsSuccess)
        {
            return gate.Error!;
        }

        var response = await LspFeatureRequests.SendAsync(
            client,
            gate.Value,
            method,
            document,
            path,
            offset,
            kind == LocationKind.References ? writer => WriteReferenceContext(writer, includeDeclaration) : null,
            cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return response.Error!;
        }

        var locations = LocationResults.Normalize(response.Value.Result);
        if (!locations.IsSuccess)
        {
            return locations.Error!;
        }

        var items = new List<FeatureLocation>(locations.Value.Locations.Count);
        foreach (var location in locations.Value.Locations)
        {
            items.Add(new FeatureLocation(location, IsExternal(location.Target, root)));
        }

        return OperationResult<LocationSet>.Success(new LocationSet(items, locations.Value.DroppedItems));
    }

    private static (string Method, string Provider) Describe(LocationKind kind) => kind switch
    {
        LocationKind.Definition => ("textDocument/definition", "definitionProvider"),
        LocationKind.Declaration => ("textDocument/declaration", "declarationProvider"),
        LocationKind.Implementation => ("textDocument/implementation", "implementationProvider"),
        LocationKind.TypeDefinition => ("textDocument/typeDefinition", "typeDefinitionProvider"),
        _ => ("textDocument/references", "referencesProvider"),
    };

    /// <summary>True when <paramref name="target"/> is not a file inside <paramref name="root"/> (a non-file URI or a file outside it).</summary>
    internal static bool IsExternal(LspDocumentUri target, WorkspaceRoot root) =>
        target.FilePath is not { } file || !file.TryGetRelativeTo(root.Path, root.Rules, out _);

    private static void WriteReferenceContext(Utf8JsonWriter writer, bool includeDeclaration)
    {
        writer.WriteStartObject("context");
        writer.WriteBoolean("includeDeclaration", includeDeclaration);
        writer.WriteEndObject();
    }
}
