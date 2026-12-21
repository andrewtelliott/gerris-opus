using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.Languages.Providers;
using Gerris.Platform.Native;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp;

/// <summary>
/// Language provider tool rows (G-279): restart a language's server, keeping its open documents, and report what a
/// language needs on this machine. Both go through the engine's trust gate: an untrusted workspace starts nothing.
/// </summary>
internal static class LanguageProviderTools
{
    private const string RestartSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "path":{"type":"string","description":"Path of a document whose language server restarts, relative to the workspace root."}
        },"required":["workspaceId","path"],"additionalProperties":false}
        """;

    private const string GuidanceSchema = """
        {"type":"object","properties":{
          "workspaceId":{"type":"string","description":"Id from get_workspace."},
          "languageId":{"type":"string","description":"A language id from the language definitions, such as ini or csharp."}
        },"required":["workspaceId","languageId"],"additionalProperties":false}
        """;

    public static IReadOnlyList<McpToolRegistration> Registrations { get; } =
    [
        new("restart_language_provider", RestartSchema, (call, ct) => RestartLanguageProviderAsync(call, ct), McpJsonContext.Default.Unit),
        new("get_language_provider_setup_guidance", GuidanceSchema, McpToolAdapters.Sync(SetupGuidance), LanguageProviderToolsJsonContext.Default.LanguageProviderGuidance),
    ];

    private static ValueTask<CallToolResult> RestartLanguageProviderAsync(McpToolCall call, CancellationToken cancellationToken) =>
        call.WithWorkspaceAsync(
            LanguageProviderToolsJsonContext.Default.RestartLanguageProviderArgs,
            (args, workspace, token) => RestartAsync(call.Session.Engine, args, workspace, token),
            cancellationToken);

    private static CallToolResult SetupGuidance(McpToolCall call) =>
        call.WithWorkspace(LanguageProviderToolsJsonContext.Default.LanguageProviderGuidanceArgs, (args, workspace) => Guidance(call.Session.Engine, args, workspace));

    private static async ValueTask<CallToolResult> RestartAsync(GerrisEngine engine, RestartLanguageProviderArgs args, Workspace workspace, CancellationToken cancellationToken)
    {
        var resolved = workspace.Root.Resolve(args.Path);
        if (!resolved.IsSuccess)
        {
            return McpResults.Failure(resolved.Error);
        }

        return McpResults.From(await engine.LanguageSessions.RestartAsync(workspace.Root, resolved.Value.Absolute, cancellationToken).ConfigureAwait(false));
    }

    private static CallToolResult Guidance(GerrisEngine engine, LanguageProviderGuidanceArgs args, Workspace workspace)
    {
        if (engine.Languages.Find(args.LanguageId) is not { } language)
        {
            return McpResults.Failure(new OperationError(ErrorCodes.NotFound, $"No language '{args.LanguageId}' is defined."));
        }

        var report = ProviderDiagnostics.Describe(
            language,
            NativeLibraryLocator.ForApplication,
            new ProviderWorkspace(workspace.Root, engine.IsTrusted(workspace.Root)));
        var prerequisites = report.Prerequisites.Select(Entry).ToList();
        return McpResults.Success(
            new LanguageProviderGuidance(report.LanguageId, report.Name, prerequisites),
            LanguageProviderToolsJsonContext.Default.LanguageProviderGuidance);
    }

    private static ProviderPrerequisiteEntry Entry(ProviderPrerequisite prerequisite) => new(
        KindName(prerequisite.Kind),
        StateName(prerequisite.State),
        prerequisite.Name,
        prerequisite.ResolvedPath,
        prerequisite.Reason,
        prerequisite.Message);

    private static string KindName(PrerequisiteKind kind) => kind switch
    {
        PrerequisiteKind.LanguageServer => "language_server",
        PrerequisiteKind.DebugAdapter => "debug_adapter",
        PrerequisiteKind.Grammar => "grammar",
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown prerequisite kind."),
    };

    private static string StateName(PrerequisiteState state) => state switch
    {
        PrerequisiteState.Ready => "ready",
        PrerequisiteState.NotConfigured => "not_configured",
        PrerequisiteState.Missing => "missing",
        PrerequisiteState.Refused => "refused",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown prerequisite state."),
    };
}
