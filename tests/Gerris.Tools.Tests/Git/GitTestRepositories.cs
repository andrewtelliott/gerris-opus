using System.Text;
using Gerris.Platform.Processes;
using Gerris.TestKit;
using Gerris.Tools.Git;

namespace Gerris.Tools.Tests.Git;

/// <summary>Real temporary repositories for the index, commit and history integration tests (G-230 to G-232).</summary>
internal static class GitTestRepositories
{
    /// <summary>
    /// Environment without the user's or the machine's Git configuration (no global, no system file, no inherited
    /// repository), so only what a test sets decides the outcome.
    /// </summary>
    public static Dictionary<string, string?> IsolatedEnvironment() => new()
    {
        ["GIT_CONFIG_GLOBAL"] = "/dev/null",
        ["GIT_CONFIG_NOSYSTEM"] = "1",
        ["GIT_DIR"] = null,
        ["GIT_WORK_TREE"] = null,
        ["GIT_INDEX_FILE"] = null,
        ["GIT_AUTHOR_NAME"] = null,
        ["GIT_AUTHOR_EMAIL"] = null,
        ["GIT_COMMITTER_NAME"] = null,
        ["GIT_COMMITTER_EMAIL"] = null,
        ["GIT_AUTHOR_DATE"] = null,
        ["GIT_COMMITTER_DATE"] = null,
    };

    /// <summary>Isolated environment that supplies a fixed author and committer identity through Git's own variables.</summary>
    public static Dictionary<string, string?> IdentityEnvironment()
    {
        var environment = IsolatedEnvironment();
        environment["GIT_AUTHOR_NAME"] = "Test Author";
        environment["GIT_AUTHOR_EMAIL"] = "author@example.invalid";
        environment["GIT_COMMITTER_NAME"] = "Test Committer";
        environment["GIT_COMMITTER_EMAIL"] = "committer@example.invalid";
        return environment;
    }

    /// <summary>A Gerris Git runner whose commits get <see cref="IdentityEnvironment"/>.</summary>
    public static GitCli Cli() => new(environment: IdentityEnvironment());

    /// <summary>Runs git in <paramref name="workingDirectory"/> with the identity environment and returns its standard output.</summary>
    public static Task<string> GitAsync(string workingDirectory, params string[] arguments) =>
        RunGitAsync(workingDirectory, IdentityEnvironment(), arguments);

    public static async Task<string> RunGitAsync(string workingDirectory, Dictionary<string, string?> environment, params string[] arguments)
    {
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var result = await ProcessRunner.RunAsync(
            new ProcessSpec("git", arguments, workingDirectory, environment),
            chunk => (chunk.Stream == OutputStream.Stdout ? stdout : stderr).Append(chunk.Text),
            cancellationToken: timeout.Token);

        var command = string.Join(' ', arguments);
        Assert.IsTrue(result.IsSuccess, $"git {command}: {result}");
        Assert.IsFalse(result.Value.Cancelled, $"git {command} timed out.");
        Assert.AreEqual(0, result.Value.ExitCode, $"git {command}: {stderr}");
        return stdout.ToString();
    }

    /// <summary>Creates a repository on branch <c>main</c> whose first commit holds <paramref name="files"/>.</summary>
    public static async Task InitWithCommitAsync(TempWorkspace workspace, params (string Path, string Content)[] files)
    {
        await GitAsync(workspace.Root, "init", "-q", "-b", "main");
        foreach (var (path, content) in files)
        {
            workspace.WriteText(path, content);
        }

        await GitAsync(workspace.Root, "add", "-A");
        await GitAsync(workspace.Root, "commit", "-q", "-m", "initial");
    }

    public static async Task<GitStatus> StatusAsync(string repository)
    {
        var parsed = GitStatusParser.Parse(await GitAsync(repository, [.. GitStatusParser.StatusArguments]));
        Assert.IsTrue(parsed.IsSuccess, parsed.ToString());
        return parsed.Value;
    }
}
