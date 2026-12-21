using System.Text.Json.Serialization;
using Gerris.Core.Workspaces;

namespace Gerris.Mcp;

/// <summary>Arguments of <c>restart_language_provider</c>: a workspace-relative document path whose language server restarts.</summary>
internal sealed class RestartLanguageProviderArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string Path { get; init; }
}

/// <summary>Arguments of <c>get_language_provider_setup_guidance</c>: the workspace and a language id from the definitions.</summary>
internal sealed class LanguageProviderGuidanceArgs : IWorkspaceArguments
{
    public required string WorkspaceId { get; init; }

    public required string LanguageId { get; init; }
}

/// <summary>One prerequisite of a language. <see cref="Kind"/> is <c>language_server</c>, <c>debug_adapter</c> or <c>grammar</c>; <see cref="State"/> is <c>ready</c>, <c>not_configured</c>, <c>missing</c> or <c>refused</c>.</summary>
internal sealed record ProviderPrerequisiteEntry(
    string Kind,
    string State,
    string Name,
    string? ResolvedPath,
    string? Reason,
    string Message);

/// <summary>What a language needs on this machine and whether it is present, in server, debug adapter, grammar order.</summary>
internal sealed record LanguageProviderGuidance(string LanguageId, string Name, IReadOnlyList<ProviderPrerequisiteEntry> Prerequisites);

/// <summary>
/// The source-generated JSON contract of the language provider tools. Same options as <see cref="McpJsonContext"/>: an
/// argument the schema does not name is an <c>invalid_argument</c>.
/// </summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RestartLanguageProviderArgs))]
[JsonSerializable(typeof(LanguageProviderGuidanceArgs))]
[JsonSerializable(typeof(ProviderPrerequisiteEntry))]
[JsonSerializable(typeof(LanguageProviderGuidance))]
internal partial class LanguageProviderToolsJsonContext : JsonSerializerContext;
