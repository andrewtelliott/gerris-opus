using System.Collections.ObjectModel;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Testing;

/// <summary>
/// Lists and runs the tests of a configured runner. Every process goes through <see cref="ExecutionService"/>, so the
/// trust gate, process-tree stop and bounded output apply here too. Listing and filtering are MSTest capabilities;
/// npm and pytest profiles can be run but report <c>unsupported</c> for listing and for filters.
/// </summary>
public static class TestRunner
{
    /// <summary>Largest number of test names one listing may return.</summary>
    public const int MaxListedTests = 10_000;

    /// <summary>File name of the TRX a run writes into its results directory.</summary>
    public const string TrxFileName = "results.trx";

    private const string ListHeader = "The following Tests are available:";

    /// <summary>Pins the dotnet CLI to English so that the parsed console lines and messages keep their known wording.</summary>
    private static readonly IReadOnlyDictionary<string, string> EnglishEnvironment = new ReadOnlyDictionary<string, string>(
        new Dictionary<string, string> { ["DOTNET_CLI_UI_LANGUAGE"] = "en", ["VSLANG"] = "1033" });

    /// <summary>
    /// Lists the test names of an MSTest profile with <c>dotnet test --list-tests</c>. Waits at most <paramref name="timeout"/>;
    /// the listing process is stopped when that elapses or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    /// <returns><c>unsupported</c> for profiles without listing, <c>timeout</c>, <c>cancelled</c>, <c>provider_failure</c>
    /// when the runner fails or prints no list, <c>limit_exceeded</c> when the list is longer than <see cref="MaxListedTests"/>
    /// or its output was truncated.</returns>
    public static async Task<OperationResult<IReadOnlyList<string>>> DiscoverAsync(
        ExecutionService service, TestRunnerProfile profile, bool noBuild, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(profile);
        if (profile.Runner != TestRunnerKind.MSTest)
        {
            return Unsupported<IReadOnlyList<string>>(profile, "test discovery");
        }

        var arguments = new List<string> { "test", profile.Manifest, "--list-tests" };
        if (noBuild)
        {
            arguments.Add("--no-build");
        }

        var started = service.Start(Command("test-list", profile.Executable, arguments, profile.WorkingDirectory));
        if (!started.IsSuccess)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(started.Error!);
        }

        var operation = started.Value;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            await operation.Completion.WaitAsync(limit.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _ = service.Stop(operation.Id);
            await operation.Completion.ConfigureAwait(false);
            return cancellationToken.IsCancellationRequested
                ? OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.Cancelled, "Test discovery was cancelled.")
                : OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.Timeout, $"Test discovery did not finish within {timeout}.");
        }

        var snapshot = operation.Snapshot();
        if (snapshot.State != ExecutionState.Succeeded)
        {
            return OperationResult<IReadOnlyList<string>>.Failure(
                ErrorCodes.ProviderFailure, snapshot.Error?.Message ?? $"dotnet test --list-tests ended {snapshot.State} (exit code {snapshot.ExitCode}).");
        }

        return snapshot.Output.Truncated
            ? OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.LimitExceeded, "The test listing output exceeded the retained size; the list may be incomplete.")
            : ParseListedTests(snapshot.Output.Text);
    }

    /// <summary>
    /// Reads the names printed after the <c>The following Tests are available:</c> header, one per line, trimmed.
    /// </summary>
    /// <returns><c>provider_failure</c> when the header is missing; <c>limit_exceeded</c> beyond <see cref="MaxListedTests"/>.</returns>
    public static OperationResult<IReadOnlyList<string>> ParseListedTests(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var names = new List<string>();
        var inList = false;
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (!inList)
            {
                inList = trimmed == ListHeader;
                continue;
            }

            if (trimmed.Length == 0)
            {
                continue;
            }

            if (names.Count == MaxListedTests)
            {
                return OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.LimitExceeded, $"More than {MaxListedTests} tests were listed.");
            }

            names.Add(trimmed);
        }

        return inList
            ? OperationResult.Success<IReadOnlyList<string>>(names)
            : OperationResult<IReadOnlyList<string>>.Failure(ErrorCodes.ProviderFailure, "The runner output had no test list.");
    }

    /// <summary>
    /// Starts a run of the profile. For MSTest the run prints per-test lines through the console logger (live results)
    /// and writes a TRX to <paramref name="resultsDirectory"/> (see <see cref="TrxFileName"/>); when <paramref name="filter"/>
    /// is set it selects only the test with that name. Other runners run their declared arguments unchanged.
    /// </summary>
    /// <param name="filter">The exact test name as listed by <see cref="DiscoverAsync"/> (data rows include their arguments), or null for every test.</param>
    /// <param name="fullyQualified">When true, <paramref name="filter"/> is matched as a substring of the fully qualified name (<c>FullyQualifiedName~</c>), for <c>Class.Method</c> names the listing does not carry.</param>
    /// <param name="workspace">The workspace failure locations are resolved against (see <see cref="TestCaseResult.File"/>); null leaves them unresolved.</param>
    /// <returns><c>unsupported</c> when a filter is requested for a non-MSTest profile; otherwise the execution service's errors.</returns>
    public static OperationResult<TestRun> StartRun(
        ExecutionService service, TestRunnerProfile profile, string resultsDirectory, string? filter, bool noBuild, bool fullyQualified = false, WorkspaceRoot? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(resultsDirectory);
        if (filter is not null && profile.Runner != TestRunnerKind.MSTest)
        {
            return Unsupported<TestRun>(profile, "test filters");
        }

        var arguments = new List<string>(profile.Arguments);
        var trxPath = profile.Runner == TestRunnerKind.MSTest ? Path.Combine(resultsDirectory, TrxFileName) : null;
        if (profile.Runner == TestRunnerKind.MSTest)
        {
            arguments.AddRange(["--logger", "console;verbosity=normal", "--logger", "trx;LogFileName=" + TrxFileName, "--results-directory", resultsDirectory]);
            if (filter is not null)
            {
                arguments.AddRange(["--filter", (fullyQualified ? "FullyQualifiedName~" : "Name=") + EscapeFilterValue(filter)]);
            }

            if (noBuild)
            {
                arguments.Add("--no-build");
            }
        }

        var started = service.Start(Command("test-run", profile.Executable, arguments, profile.WorkingDirectory));
        return started.IsSuccess
            ? OperationResult.Success(new TestRun(started.Value, trxPath, workspace))
            : OperationResult<TestRun>.Failure(started.Error!);
    }

    /// <summary>
    /// Escapes a value for a VSTest filter: backslash-escapes the operators <c>( ) &amp; | = ! ~</c> and the escape
    /// character itself, so a name such as <c>Adds (1,2)</c> is matched literally.
    /// </summary>
    public static string EscapeFilterValue(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var builder = new StringBuilder(value.Length + 8);
        foreach (var c in value)
        {
            if (c is '\\' or '(' or ')' or '&' or '|' or '=' or '!' or '~')
            {
                builder.Append('\\');
            }

            builder.Append(c);
        }

        return builder.ToString();
    }

    private static ExecutionCommand Command(string id, string executable, IReadOnlyList<string> arguments, string? workingDirectory) =>
        new()
        {
            Id = id,
            Kind = ExecutionCommandKind.Test,
            Executable = executable,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            Environment = EnglishEnvironment,
        };

    private static OperationResult<T> Unsupported<T>(TestRunnerProfile profile, string capability) =>
        OperationResult<T>.Failure(ErrorCodes.Unsupported, $"Test runner '{profile.Id}' does not support {capability}.");
}
