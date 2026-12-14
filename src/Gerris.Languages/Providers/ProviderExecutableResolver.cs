using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Platform.Processes;

namespace Gerris.Languages.Providers;

/// <summary>The workspace a provider would serve, and whether the user granted it execution trust.</summary>
public sealed record ProviderWorkspace(WorkspaceRoot Root, bool IsTrusted);

/// <summary>
/// Turns a configured provider command into a launchable <see cref="ProcessSpec"/> with an absolute executable, or
/// refuses. This is the only way a language server or debug adapter command becomes a process, and the trust rule is:
/// <list type="number">
/// <item>Configuration read from the workspace (<see cref="DefinitionOrigin.Workspace"/>) is honoured only when the
/// workspace is trusted. Untrusted workspace configuration never resolves, whatever the command names.</item>
/// <item>An executable that lies inside the workspace (after resolving symbolic links) runs only when the workspace
/// is trusted, whoever configured it. This covers workspace-relative commands, absolute paths into the workspace,
/// links that lead into it, and PATH entries inside it.</item>
/// <item>Otherwise the command is an absolute path, used as configured, or a bare name looked up on the trusted
/// search path: the absolute entries of PATH (relative and empty entries, which mean "current directory", are
/// never searched), minus entries inside an untrusted workspace.</item>
/// </list>
/// Refusals are <see cref="ErrorCodes.PermissionDenied"/> with <c>reason = workspace_untrusted</c>; a missing
/// executable is <see cref="ErrorCodes.ProviderUnavailable"/>. Arguments and environment of an accepted command are
/// passed through unchanged: they come from configuration that rule 1 already accepted.
/// </summary>
public static class ProviderExecutableResolver
{
    public const string WorkspaceUntrusted = "workspace_untrusted";

    /// <param name="command">The configured command.</param>
    /// <param name="origin">Where the configuration naming the command was read from.</param>
    /// <param name="workspace">The open workspace, or null when there is none.</param>
    /// <param name="searchPath">The PATH to search for bare names; the process PATH when null.</param>
    public static OperationResult<ProcessSpec> Resolve(ProviderCommand command, DefinitionOrigin origin, ProviderWorkspace? workspace, string? searchPath = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        var name = command.Command;
        if (origin == DefinitionOrigin.Workspace && workspace is not { IsTrusted: true })
        {
            return Denied(name, $"'{name}' is configured by the workspace, which is not trusted. Trust the workspace to allow it to start programs.");
        }

        string executable;
        if (Path.IsPathFullyQualified(name))
        {
            executable = Path.GetFullPath(name);
        }
        else if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            if (workspace is null)
            {
                return Failure(ErrorCodes.InvalidState, name, "no_workspace", $"'{name}' is relative to a workspace, and no workspace is open.");
            }

            var confined = workspace.Root.Resolve(name);
            if (!confined.IsSuccess)
            {
                return OperationResult<ProcessSpec>.Failure(confined.Error);
            }

            executable = confined.Value.Absolute.Value;
        }
        else if (ExecutableLocator.Resolve(name, TrustedSearchPath(searchPath, workspace)) is { } found)
        {
            executable = found;
        }
        else
        {
            return Failure(ErrorCodes.ProviderUnavailable, name, "not_found", $"'{name}' was not found on the trusted search path. Install it or configure an absolute path.");
        }

        if (!File.Exists(executable))
        {
            return Failure(ErrorCodes.ProviderUnavailable, name, "not_found", $"'{executable}' does not exist.");
        }

        if (workspace is { IsTrusted: false })
        {
            // Canonical containment: a link outside the workspace that leads into it counts as inside.
            var inside = workspace.Root.Resolve(executable);
            if (inside.IsSuccess)
            {
                return Denied(name, $"'{executable}' is inside the workspace, which is not trusted. Trust the workspace to allow it to start programs.");
            }

            if (inside.Error.Code != ErrorCodes.OutsideWorkspace)
            {
                return OperationResult<ProcessSpec>.Failure(inside.Error);
            }
        }

        Dictionary<string, string?>? environment = null;
        if (command.Environment.Count > 0)
        {
            environment = new Dictionary<string, string?>(command.Environment.Count);
            foreach (var (key, value) in command.Environment)
            {
                environment[key] = value;
            }
        }

        return OperationResult.Success(new ProcessSpec(executable, command.Arguments, workspace?.Root.Path.Value, environment));
    }

    /// <summary>PATH override for the locator holding only the entries a bare name may be resolved from.</summary>
    private static Dictionary<string, string?> TrustedSearchPath(string? searchPath, ProviderWorkspace? workspace)
    {
        var trusted = new List<string>();
        foreach (var entry in (searchPath ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            if (Path.IsPathFullyQualified(entry) && !(workspace is { IsTrusted: false } && workspace.Root.Resolve(entry).IsSuccess))
            {
                trusted.Add(entry);
            }
        }

        return new Dictionary<string, string?> { ["PATH"] = string.Join(Path.PathSeparator, trusted) };
    }

    private static OperationResult<ProcessSpec> Denied(string command, string message) =>
        Failure(ErrorCodes.PermissionDenied, command, WorkspaceUntrusted, message);

    private static OperationResult<ProcessSpec> Failure(string code, string command, string reason, string message) =>
        OperationResult<ProcessSpec>.Failure(code, message, new Dictionary<string, string> { ["reason"] = reason, ["command"] = command });
}
