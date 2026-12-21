using System.Text.Json.Serialization;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of the navigation tools: a caret and the page to return. <see cref="IncludeDeclaration"/> applies to
/// <c>find_references</c> only; when it is absent the declaration is included.
/// </summary>
internal sealed class NavigationArgs : ICaretArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Offset { get; init; }

    public string? Cursor { get; init; }

    public bool? IncludeDeclaration { get; init; }
}

/// <summary>
/// One location as the client sees it: the workspace-relative <see cref="Path"/> when the target is inside the
/// workspace, and no URI, so a target outside the workspace is masked (<see cref="Path"/> null, <see cref="IsExternal"/>).
/// <see cref="Length"/> is the UTF-16 length of the range, omitted when an offset is unknown.
/// </summary>
internal sealed record NavigationItem(string? Path, bool IsExternal, TextPosition Start, TextPosition End, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Length);

/// <summary>The locations of one page of a navigation request, at the document version the request used.</summary>
internal sealed record NavigationResult(string Path, long Version, int DroppedItems, IReadOnlyList<NavigationItem> Items, string? NextCursor);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NavigationArgs))]
[JsonSerializable(typeof(NavigationResult))]
[JsonSerializable(typeof(NavigationItem))]
internal sealed partial class NavigationJsonContext : JsonSerializerContext;
