using System.Globalization;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// The navigation tools (LSP location requests): definition, declaration, implementation, type definition and
/// references. Each returns one page of locations at the document version it used; a server without the provider fails
/// with <c>ProviderUnavailable</c>, so an unsupported request is explicit.
/// </summary>
internal static class NavigationTools
{
    private const string PagedSchema =
        "{\"type\":\"object\",\"properties\":{" + CompletionTools.DocumentProperties + "," + """
          "cursor":{"type":"string","description":"nextCursor of the previous page."}
        },"required":["workspaceId","path","offset"],"additionalProperties":false}
        """;

    private const string ReferencesSchema =
        "{\"type\":\"object\",\"properties\":{" + CompletionTools.DocumentProperties + "," + """
          "cursor":{"type":"string","description":"nextCursor of the previous page."},
          "includeDeclaration":{"type":"boolean","description":"Whether the declaration is among the references. Defaults to true."}
        },"required":["workspaceId","path","offset"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("find_definition", PagedSchema, (call, ct) => Locate(call, NavigationKind.Definition, ct), NavigationJsonContext.Default.NavigationResult),
        new("find_declaration", PagedSchema, (call, ct) => Locate(call, NavigationKind.Declaration, ct), NavigationJsonContext.Default.NavigationResult),
        new("find_implementation", PagedSchema, (call, ct) => Locate(call, NavigationKind.Implementation, ct), NavigationJsonContext.Default.NavigationResult),
        new("find_references", ReferencesSchema, (call, ct) => Locate(call, NavigationKind.References, ct), NavigationJsonContext.Default.NavigationResult),
        new("get_type_definition", PagedSchema, (call, ct) => Locate(call, NavigationKind.TypeDefinition, ct), NavigationJsonContext.Default.NavigationResult),
    ];

    private static ValueTask<CallToolResult> Locate(McpToolCall call, NavigationKind kind, CancellationToken cancellationToken) =>
        CompletionTools.WithSession(
            call,
            NavigationJsonContext.Default.NavigationArgs,
            (args, document, root, session, openSnapshot, token) => LocateBody(kind, args, document, root, session, openSnapshot, token),
            cancellationToken);

    private static async ValueTask<CallToolResult> LocateBody(NavigationKind kind, NavigationArgs args, OpenDocument document, WorkspaceRoot root, LanguageServerSession session, Func<AbsolutePath, TextSnapshot?> openSnapshot, CancellationToken cancellationToken)
    {
        var located = await LanguageFeatures.LocateAsync(session, document.Document, document.Location.Absolute, args.Offset, kind, root, args.IncludeDeclaration ?? true, openSnapshot, cancellationToken).ConfigureAwait(false);
        if (!located.IsSuccess)
        {
            return McpResults.Failure(located.Error);
        }

        var list = located.Value!;
        var items = list.Locations.Select(location => new NavigationItem(location.Path, location.IsExternal, TextPosition.From(location.Start), TextPosition.From(location.End), TextPosition.LengthOf(location.Start, location.End))).ToList();
        var page = McpPaging.Items(items, list.Version.ToString(CultureInfo.InvariantCulture), args.Cursor, NavigationJsonContext.Default.NavigationItem);
        if (!page.IsSuccess)
        {
            return McpResults.Failure(page.Error);
        }

        return McpResults.Success(
            new NavigationResult(args.Path, list.Version, list.DroppedItems, page.Value!.Items, page.Value.NextCursor),
            NavigationJsonContext.Default.NavigationResult);
    }
}
