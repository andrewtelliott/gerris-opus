using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Search;
using Gerris.Core.Workspaces;

namespace Gerris.Tools.Testing;

/// <summary>The test runner a profile drives.</summary>
public enum TestRunnerKind
{
    /// <summary>An MSTest project, run with <c>dotnet test</c>.</summary>
    MSTest,

    /// <summary>A package whose <c>package.json</c> defines a <c>test</c> script, run with <c>npm test</c>.</summary>
    Npm,

    /// <summary>A pytest configuration (<c>pytest.ini</c> or a <c>[tool.pytest]</c> table in <c>pyproject.toml</c>), run with <c>python -m pytest</c>.</summary>
    Pytest,
}

/// <summary>
/// A test runner configured in the workspace. Describes the command to run; nothing is started by discovery.
/// </summary>
/// <param name="Id">Stable identifier from the runner and the manifest, for example <c>npm:web/package.json</c>.</param>
/// <param name="Manifest">The workspace-relative file that configures the runner.</param>
/// <param name="Executable">The program to run (<c>dotnet</c>, <c>npm</c> or <c>python</c>).</param>
/// <param name="Arguments">The arguments that run the suite.</param>
/// <param name="WorkingDirectory">The workspace-relative directory to run from; null for the workspace root.</param>
public sealed record TestRunnerProfile(
    string Id,
    TestRunnerKind Runner,
    string Manifest,
    string Executable,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory);

/// <summary>A manifest that discovery could not use, and why. Other profiles are still returned.</summary>
public sealed record TestProfileProblem(string Path, string Message);

/// <summary>Profiles in walk order, with the manifests that could not be read or parsed.</summary>
public sealed record TestProfileDiscoveryResult(IReadOnlyList<TestRunnerProfile> Profiles, IReadOnlyList<TestProfileProblem> Problems);

/// <summary>
/// Detects configured test runners from their manifests in one lazy <see cref="WorkspaceWalker"/> pass, honouring the
/// same exclusions as the rest of the workspace. Detection never starts a runner.
/// <list type="bullet">
/// <item><description>MSTest: a <c>.csproj</c>, <c>.fsproj</c> or <c>.vbproj</c> that mentions MSTest (any case).</description></item>
/// <item><description>npm: a <c>package.json</c> with a non-empty <c>scripts.test</c> string.</description></item>
/// <item><description>pytest: a <c>pytest.ini</c>, or a <c>pyproject.toml</c> with a <c>[tool.pytest</c> table in a directory that has no <c>pytest.ini</c> (pytest prefers that file).</description></item>
/// </list>
/// </summary>
public static class TestProfileDiscovery
{
    /// <summary>Largest manifest read; a bigger file is reported as a problem rather than read.</summary>
    public const int MaxManifestBytes = 256 * 1024;

    /// <summary>Bound on the number of profiles returned.</summary>
    public const int MaxProfiles = 1000;

    /// <summary>
    /// Errors: <c>limit_exceeded</c> (more than <see cref="MaxProfiles"/> runners), <c>cancelled</c>.
    /// Unreadable or malformed manifests are reported in <see cref="TestProfileDiscoveryResult.Problems"/>.
    /// </summary>
    public static OperationResult<TestProfileDiscoveryResult> Discover(
        WorkspaceRoot root, IgnoreRules exclusions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(exclusions);

        var manifestCase = root.Rules.Case == PathCaseSensitivity.Insensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var profiles = new List<TestRunnerProfile>();
        var problems = new List<TestProfileProblem>();
        var pytestIniDirectories = new HashSet<string>(StringComparer.Ordinal);
        var pyprojectCandidates = new List<(TestRunnerProfile Profile, string Directory)>();

        foreach (var (path, fullPath) in WorkspaceWalker.Files(root, exclusions))
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return OperationResult<TestProfileDiscoveryResult>.Failure(ErrorCodes.Cancelled, "Test profile discovery was cancelled.");
            }

            var value = path.Value;
            var slash = value.LastIndexOf('/');
            var name = value.AsSpan(slash + 1);
            var directory = slash < 0 ? string.Empty : value[..slash];

            if (IsMSBuildProject(name))
            {
                if (ReadManifest(value, fullPath, problems) is { } project && project.Contains("MSTest", StringComparison.OrdinalIgnoreCase))
                {
                    profiles.Add(Profile(TestRunnerKind.MSTest, value, "dotnet", ["test", value], null));
                }
            }
            else if (name.Equals("package.json", manifestCase))
            {
                if (ReadManifest(value, fullPath, problems) is { } json && HasNpmTestScript(json, value, problems))
                {
                    profiles.Add(Profile(TestRunnerKind.Npm, value, "npm", ["test"], WorkingDirectory(directory)));
                }
            }
            else if (name.Equals("pytest.ini", manifestCase))
            {
                pytestIniDirectories.Add(directory);
                profiles.Add(Profile(TestRunnerKind.Pytest, value, "python", ["-m", "pytest"], WorkingDirectory(directory)));
            }
            else if (name.Equals("pyproject.toml", manifestCase))
            {
                if (ReadManifest(value, fullPath, problems) is { } toml && HasPytestTable(toml))
                {
                    pyprojectCandidates.Add((Profile(TestRunnerKind.Pytest, value, "python", ["-m", "pytest"], WorkingDirectory(directory)), directory));
                }
            }

            if (profiles.Count > MaxProfiles)
            {
                return OperationResult<TestProfileDiscoveryResult>.Failure(ErrorCodes.LimitExceeded, $"More than {MaxProfiles} test runners were found.");
            }
        }

        foreach (var (profile, directory) in pyprojectCandidates)
        {
            if (!pytestIniDirectories.Contains(directory))
            {
                profiles.Add(profile);
            }
        }

        if (profiles.Count > MaxProfiles)
        {
            return OperationResult<TestProfileDiscoveryResult>.Failure(ErrorCodes.LimitExceeded, $"More than {MaxProfiles} test runners were found.");
        }

        return OperationResult.Success(new TestProfileDiscoveryResult(profiles, problems));
    }

    /// <summary>
    /// The profile with the given <paramref name="id"/>. Errors: <c>invalid_argument</c> (empty id), <c>not_found</c>.
    /// </summary>
    public static OperationResult<TestRunnerProfile> Select(IReadOnlyList<TestRunnerProfile> profiles, string id)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        if (string.IsNullOrWhiteSpace(id))
        {
            return OperationResult<TestRunnerProfile>.Failure(ErrorCodes.InvalidArgument, "A test profile id is required.");
        }

        foreach (var profile in profiles)
        {
            if (profile.Id == id)
            {
                return OperationResult.Success(profile);
            }
        }

        return OperationResult<TestRunnerProfile>.Failure(ErrorCodes.NotFound, $"No test profile '{id}' was detected.");
    }

    private static TestRunnerProfile Profile(TestRunnerKind runner, string manifest, string executable, string[] arguments, string? workingDirectory)
    {
        var prefix = runner switch
        {
            TestRunnerKind.MSTest => "mstest",
            TestRunnerKind.Npm => "npm",
            _ => "pytest",
        };
        return new TestRunnerProfile($"{prefix}:{manifest}", runner, manifest, executable, arguments, workingDirectory);
    }

    private static string? WorkingDirectory(string directory) => directory.Length == 0 ? null : directory;

    private static bool IsMSBuildProject(ReadOnlySpan<char> name) =>
        name.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".vbproj", StringComparison.OrdinalIgnoreCase);

    private static string? ReadManifest(string path, string fullPath, List<TestProfileProblem> problems)
    {
        try
        {
            if (new FileInfo(fullPath).Length > MaxManifestBytes)
            {
                problems.Add(new TestProfileProblem(path, $"is larger than {MaxManifestBytes} bytes and was not read."));
                return null;
            }

            return File.ReadAllText(fullPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            problems.Add(new TestProfileProblem(path, $"could not be read: {e.Message}"));
            return null;
        }
    }

    private static bool HasNpmTestScript(string json, string path, List<TestProfileProblem> problems)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("scripts", out var scripts)
                && scripts.ValueKind == JsonValueKind.Object
                && scripts.TryGetProperty("test", out var test)
                && test.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(test.GetString());
        }
        catch (JsonException e)
        {
            problems.Add(new TestProfileProblem(path, $"is not valid JSON: {e.Message}"));
            return false;
        }
    }

    private static bool HasPytestTable(string toml)
    {
        foreach (var line in toml.Split('\n'))
        {
            if (line.TrimStart().StartsWith("[tool.pytest", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
