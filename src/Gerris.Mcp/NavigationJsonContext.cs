using System.Text.Json.Serialization;
using Gerris.Languages.Lsp;

namespace Gerris.Mcp;

/// <summary>
/// Arguments of the navigation tools: a caret and the page to return. <see cref="IncludeDeclaration"/> applies to
/// <c>find_references</c> only; when it is absent the declaration is included.
/// </summary>
internal sealed class NavigationArgs : ICaretArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }

    public required int Position { get; init; }

    public string? Cursor { get; init; }

    public bool? IncludeDeclaration { get; init; }
}

/// <summary>The locations of one page of a navigation request, at the document version the request used.</summary>
internal sealed record NavigationResult(string Path, long Version, int DroppedItems, IReadOnlyList<NavigationLocation> Items, string? NextCursor);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(NavigationArgs))]
[JsonSerializable(typeof(NavigationResult))]
[JsonSerializable(typeof(NavigationLocation))]
internal sealed partial class NavigationJsonContext : JsonSerializerContext;
