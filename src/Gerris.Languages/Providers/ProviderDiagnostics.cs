using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Platform.Native;

namespace Gerris.Languages.Providers;

/// <summary>What a prerequisite is.</summary>
public enum PrerequisiteKind
{
    LanguageServer,
    DebugAdapter,
    Grammar,
}

/// <summary>
/// The state of a prerequisite on this machine. <see cref="NotConfigured"/> means the definition declares none;
/// <see cref="Missing"/> means it declares one that is not installed; <see cref="Refused"/> means Gerris will not run it
/// under the current trust.
/// </summary>
public enum PrerequisiteState
{
    Ready,
    NotConfigured,
    Missing,
    Refused,
}

/// <summary>One prerequisite of a language. <see cref="Name"/> is the exact command or library asked for.</summary>
/// <param name="Kind">Which kind of prerequisite this is.</param>
/// <param name="State">Whether Gerris can use it right now.</param>
/// <param name="Name">The configured command, or <c>tree-sitter-&lt;grammar&gt;</c> for a grammar; empty when not configured.</param>
/// <param name="ResolvedPath">The absolute executable or library path when <see cref="State"/> is Ready; otherwise null.</param>
/// <param name="Reason">The machine-readable reason from the refusal or failure, such as <c>not_found</c>; otherwise null.</param>
/// <param name="Message">A sentence a person can act on.</param>
public sealed record ProviderPrerequisite(
    PrerequisiteKind Kind,
    PrerequisiteState State,
    string Name,
    string? ResolvedPath,
    string? Reason,
    string Message);

/// <summary>The prerequisites of one language, in server, debug adapter, grammar order.</summary>
public sealed record LanguageProviderReport(string LanguageId, string Name, IReadOnlyList<ProviderPrerequisite> Prerequisites);

/// <summary>
/// Reports what each language definition needs and whether this machine has it (G-156). One report shape serves the
/// UI and MCP. It only probes: it resolves executables through <see cref="ProviderExecutableResolver"/> and checks
/// grammar libraries by path. It never launches a process, loads a grammar, or downloads anything, and nothing about a
/// language is hard-coded here: the definitions carry the commands.
/// </summary>
public static class ProviderDiagnostics
{
    /// <summary>Reports every language in <paramref name="registry"/>, in its order.</summary>
    public static IReadOnlyList<LanguageProviderReport> DescribeAll(
        LanguageRegistry registry,
        NativeLibraryLocator libraries,
        ProviderWorkspace? workspace = null,
        string? searchPath = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(libraries);
        return [.. registry.Languages.Select(language => Describe(language, libraries, workspace, searchPath))];
    }

    /// <summary>Reports one language. <paramref name="workspace"/> null means no workspace is open.</summary>
    /// <param name="searchPath">The PATH to search for bare command names; null uses the process PATH.</param>
    public static LanguageProviderReport Describe(
        LanguageDefinition language,
        NativeLibraryLocator libraries,
        ProviderWorkspace? workspace = null,
        string? searchPath = null)
    {
        ArgumentNullException.ThrowIfNull(language);
        ArgumentNullException.ThrowIfNull(libraries);
        return new LanguageProviderReport(language.Id, language.DisplayName, [
            Command(PrerequisiteKind.LanguageServer, "language server", "languageServer", language.LanguageServer, language.LanguageServerCommandOrigin, workspace, searchPath),
            Command(PrerequisiteKind.DebugAdapter, language.DebugAdapter is { } adapter ? $"debug adapter for type '{adapter.Type}'" : "debug adapter",
                "debugAdapter", language.DebugAdapter?.Provider, language.DebugAdapterCommandOrigin, workspace, searchPath),
            Grammar(language.Grammar, libraries),
        ]);
    }

    /// <param name="what">The prerequisite as a person names it, e.g. "debug adapter for type 'coreclr'".</param>
    /// <param name="configKey">The language definition key that declares the command, named in the message.</param>
    private static ProviderPrerequisite Command(
        PrerequisiteKind kind,
        string what,
        string configKey,
        ProviderCommand? command,
        DefinitionOrigin origin,
        ProviderWorkspace? workspace,
        string? searchPath)
    {
        if (command is null)
        {
            return new ProviderPrerequisite(kind, PrerequisiteState.NotConfigured, string.Empty, null, null,
                $"No {what} is configured for this language. Declare it as \"{configKey}\" in its language definition.");
        }

        var resolved = ProviderExecutableResolver.Resolve(command, origin, workspace, searchPath);
        if (resolved.IsSuccess)
        {
            return new ProviderPrerequisite(kind, PrerequisiteState.Ready, command.Command, resolved.Value.Executable, null,
                $"{Capitalize(what)} '{command.Command}' is available at '{resolved.Value.Executable}', from the {OriginName(origin)} language definition.");
        }

        var error = resolved.Error!;
        var reason = error.Details?.GetValueOrDefault("reason");
        var state = error.Code == ErrorCodes.PermissionDenied ? PrerequisiteState.Refused : PrerequisiteState.Missing;
        return new ProviderPrerequisite(kind, state, command.Command, null, reason,
            $"{Capitalize(what)} cannot start: {error.Message} Its command is set by \"{configKey}\" in the {OriginName(origin)} language definition.");
    }

    private static ProviderPrerequisite Grammar(string? grammarId, NativeLibraryLocator libraries)
    {
        if (grammarId is null)
        {
            return new ProviderPrerequisite(PrerequisiteKind.Grammar, PrerequisiteState.NotConfigured, string.Empty, null, null,
                "No Tree-sitter grammar is configured for this language; TextMate highlighting applies if it has one.");
        }

        var name = "tree-sitter-" + grammarId;
        var located = libraries.Resolve(name);
        return located.IsSuccess
            ? new ProviderPrerequisite(PrerequisiteKind.Grammar, PrerequisiteState.Ready, name, located.Value, null,
                $"Grammar library '{name}' is available at '{located.Value}'.")
            : new ProviderPrerequisite(PrerequisiteKind.Grammar, PrerequisiteState.Missing, name, null, ErrorCodes.NotFound,
                $"Grammar library '{name}' is not usable: {located.Error!.Message}");
    }

    private static string Capitalize(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>Names the file a command came from, so a user override is told apart from the built-in definition.</summary>
    private static string OriginName(DefinitionOrigin origin) => origin switch
    {
        DefinitionOrigin.BuiltIn => "built-in",
        DefinitionOrigin.User => "user",
        _ => "workspace",
    };
}
