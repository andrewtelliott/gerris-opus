using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;

namespace Gerris.Tools.Execution;

/// <summary>What a discovered file is to the build tooling.</summary>
public enum ProjectKind
{
    /// <summary>A .NET solution (<c>.sln</c> or <c>.slnx</c>).</summary>
    Solution,

    /// <summary>A .NET project (<c>.csproj</c>, <c>.fsproj</c> or <c>.vbproj</c>).</summary>
    DotNetProject,

    /// <summary>A Node package manifest (<c>package.json</c>).</summary>
    NodePackage,
}

/// <summary>A buildable project file inside the workspace.</summary>
public readonly record struct DiscoveredProject(ProjectKind Kind, WorkspacePath Path);

/// <summary>Projects in walk order; <see cref="Truncated"/> when more existed than the requested limit.</summary>
public sealed record ProjectDiscoveryResult(IReadOnlyList<DiscoveredProject> Projects, bool Truncated);

/// <summary>
/// Finds solutions, .NET projects and Node packages by file name alone (contents are never read) in one lazy
/// <see cref="WorkspaceWalker"/> pass: excluded directories (node_modules, bin, obj, .git, ...) are never entered,
/// links are not followed, and the order is the walker's deterministic path order.
/// </summary>
public static class ProjectDiscovery
{
    /// <summary>Default bound on the number of projects returned.</summary>
    public const int DefaultMaxProjects = 1000;

    /// <summary>
    /// Discovers up to <paramref name="maxProjects"/> projects; the walk stops as soon as one more is found.
    /// Errors: <c>invalid_argument</c> (non-positive limit), <c>cancelled</c>.
    /// </summary>
    public static OperationResult<ProjectDiscoveryResult> Discover(
        WorkspaceRoot root, IgnoreRules exclusions, int maxProjects = DefaultMaxProjects, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(exclusions);
        if (maxProjects <= 0)
        {
            return OperationResult<ProjectDiscoveryResult>.Failure(ErrorCodes.InvalidArgument, "The project limit must be positive.");
        }

        var manifestCase = root.Rules.Case == PathCaseSensitivity.Insensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var projects = new List<DiscoveredProject>();
        foreach (var (path, _) in WorkspaceWalker.Files(root, exclusions))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return OperationResult<ProjectDiscoveryResult>.Failure(ErrorCodes.Cancelled, "Project discovery was cancelled.");
            }

            if (Classify(path.Value, manifestCase) is not { } kind)
            {
                continue;
            }

            if (projects.Count == maxProjects)
            {
                return OperationResult.Success(new ProjectDiscoveryResult(projects, Truncated: true));
            }

            projects.Add(new DiscoveredProject(kind, path));
        }

        return OperationResult.Success(new ProjectDiscoveryResult(projects, Truncated: false));
    }

    /// <summary>
    /// Kind by file name. MSBuild extensions match in any case; <c>package.json</c> follows the file system's case
    /// rules because Node only reads that exact name.
    /// </summary>
    private static ProjectKind? Classify(string path, StringComparison manifestCase)
    {
        var name = path.AsSpan(path.LastIndexOf('/') + 1);
        if (name.Equals("package.json", manifestCase))
        {
            return ProjectKind.NodePackage;
        }

        var extension = Path.GetExtension(name);
        if (extension.Length == name.Length)
        {
            return null; // a dot-file such as ".csproj" names no project
        }

        if (extension.Equals(".sln", StringComparison.OrdinalIgnoreCase) || extension.Equals(".slnx", StringComparison.OrdinalIgnoreCase))
        {
            return ProjectKind.Solution;
        }

        return extension.Equals(".csproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".fsproj", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".vbproj", StringComparison.OrdinalIgnoreCase)
            ? ProjectKind.DotNetProject
            : null;
    }
}
