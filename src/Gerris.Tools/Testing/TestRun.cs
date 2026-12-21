using System.Globalization;
using System.Text;
using Gerris.Core.Paths;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Testing;

/// <summary>Where a test run stands.</summary>
public enum TestRunStatus
{
    /// <summary>The runner process is still going.</summary>
    Running,

    /// <summary>The runner exited 0 and reported its tests.</summary>
    Completed,

    /// <summary>The runner exited non-zero (a test failed or the run errored) or could not start.</summary>
    Failed,

    /// <summary>The filter selected no test. This is an explicit outcome, never a success.</summary>
    NoMatch,

    /// <summary>The run was stopped before it finished.</summary>
    Cancelled,
}

/// <summary>A test run read at one point in time.</summary>
/// <param name="Passed">Cases with outcome <see cref="TestOutcome.Passed"/>.</param>
/// <param name="Failed">Cases with outcome <see cref="TestOutcome.Failed"/>.</param>
/// <param name="Skipped">Cases with outcome <see cref="TestOutcome.Skipped"/>.</param>
/// <param name="Cases">The cases read so far, in the order the runner reported them.</param>
/// <param name="Partial">True when <paramref name="Cases"/> came from console output rather than the final TRX. A running, cancelled or failed run is partial; so is one whose TRX could not be read.</param>
/// <param name="Error">The launch error or TRX read error; null otherwise.</param>
public sealed record TestRunSnapshot(
    TestRunStatus Status,
    int Passed,
    int Failed,
    int Skipped,
    IReadOnlyList<TestCaseResult> Cases,
    bool Partial,
    string? Error);

/// <summary>
/// A started test run. While the runner is going, <see cref="Snapshot"/> reads the per-test lines of the dotnet console
/// logger; when the process exits normally the final TRX replaces them. A run that is cancelled, or that ends without a
/// readable TRX, keeps the lines it produced and reports them as partial. Runners without a TRX report no cases.
/// </summary>
public sealed class TestRun
{
    private const string NoMatchMarker = "No test matches the given testcase filter";

    private readonly object _gate = new();
    private readonly string? _trxPath;
    private readonly WorkspaceRoot? _workspace;
    private TestRunSnapshot? _final;

    internal TestRun(ExecutionOperation execution, string? trxPath, WorkspaceRoot? workspace = null)
    {
        Execution = execution;
        _trxPath = trxPath;
        _workspace = workspace;
    }

    /// <summary>The execution behind this run. Its <see cref="ExecutionOperation.Completion"/> ends the run.</summary>
    public ExecutionOperation Execution { get; }

    /// <summary>True once the runner process has exited or the run was stopped; the run's snapshot no longer changes.</summary>
    public bool IsFinished => Execution.Snapshot().State != ExecutionState.Running;

    /// <summary>Reads the run as it is now. Once the process has finished the result does not change.</summary>
    public TestRunSnapshot Snapshot()
    {
        var execution = Execution.Snapshot();
        if (execution.State == ExecutionState.Running)
        {
            return Build(TestRunStatus.Running, LiveCases(execution.Output.Text, complete: false), partial: true, error: null);
        }

        lock (_gate)
        {
            _final ??= Finish(execution);
            return _final;
        }
    }

    private TestRunSnapshot Finish(ExecutionSnapshot execution)
    {
        var text = execution.Output.Text;
        if (execution.State == ExecutionState.Cancelled)
        {
            return Build(TestRunStatus.Cancelled, LiveCases(text, complete: true), partial: true, error: null);
        }

        if (execution.Error is not null)
        {
            return Build(TestRunStatus.Failed, LiveCases(text, complete: true), partial: true, error: execution.Error.Message);
        }

        if (text.Contains(NoMatchMarker, StringComparison.Ordinal))
        {
            return Build(TestRunStatus.NoMatch, [], partial: false, error: null);
        }

        var status = execution.State == ExecutionState.Succeeded ? TestRunStatus.Completed : TestRunStatus.Failed;
        if (_trxPath is null || !File.Exists(_trxPath))
        {
            return Build(status, LiveCases(text, complete: true), partial: true, error: null);
        }

        var read = TestResultReader.ReadFile(_trxPath, TestResultFormat.Trx, workspace: _workspace);
        return read.IsSuccess
            ? Build(status, read.Value, partial: false, error: null)
            : Build(status, LiveCases(text, complete: true), partial: true, error: read.Error!.Message);
    }

    private IReadOnlyList<TestCaseResult> LiveCases(string text, bool complete) =>
        _trxPath is null ? [] : TestConsoleParser.Parse(text, complete);

    private static TestRunSnapshot Build(TestRunStatus status, IReadOnlyList<TestCaseResult> cases, bool partial, string? error)
    {
        var passed = 0;
        var failed = 0;
        var skipped = 0;
        foreach (var testCase in cases)
        {
            switch (testCase.Outcome)
            {
                case TestOutcome.Passed:
                    passed++;
                    break;
                case TestOutcome.Failed:
                    failed++;
                    break;
                case TestOutcome.Skipped:
                    skipped++;
                    break;
            }
        }

        return new TestRunSnapshot(status, passed, failed, skipped, cases, partial, error);
    }
}

/// <summary>
/// Reads the per-test lines of the dotnet console logger at normal verbosity, for example
/// <c>  Passed Adds (1,2,3) [&lt; 1 ms]</c>. A failed test is followed by <c>Error Message:</c>, its message lines, and
/// <c>Stack Trace:</c>; only the message is kept. Result lines are indented by exactly two spaces, which separates them
/// from message and stack lines. Parsing is bounded by <see cref="TestResultReader.MaxCases"/> and
/// <see cref="TestResultReader.MaxMessageLength"/>.
/// </summary>
internal static class TestConsoleParser
{
    /// <summary>Parses <paramref name="text"/>. When <paramref name="complete"/> is false the text after its last newline is ignored, since it may still be growing.</summary>
    public static IReadOnlyList<TestCaseResult> Parse(string text, bool complete)
    {
        var lines = text.Split('\n');
        var end = complete ? lines.Length : lines.Length - 1;
        var cases = new List<TestCaseResult>();
        Pending? pending = null;
        for (var i = 0; i < end; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (TryReadResultLine(line, out var next))
            {
                if (pending is not null)
                {
                    if (cases.Count == TestResultReader.MaxCases)
                    {
                        return cases;
                    }

                    cases.Add(pending.ToCase());
                }

                pending = next;
                continue;
            }

            if (pending is null)
            {
                continue;
            }

            var trimmed = line.Trim();
            if (trimmed == "Error Message:")
            {
                pending.InMessage = true;
            }
            else if (trimmed == "Stack Trace:" || trimmed.StartsWith("Total tests:", StringComparison.Ordinal) || trimmed.StartsWith("Test Run ", StringComparison.Ordinal))
            {
                pending.InMessage = false;
            }
            else if (pending.InMessage && trimmed.Length > 0)
            {
                pending.AppendMessage(trimmed);
            }
        }

        if (pending is not null && cases.Count < TestResultReader.MaxCases)
        {
            cases.Add(pending.ToCase());
        }

        return cases;
    }

    private static bool TryReadResultLine(string line, out Pending? pending)
    {
        pending = null;
        if (!line.StartsWith("  ", StringComparison.Ordinal) || line.StartsWith("   ", StringComparison.Ordinal))
        {
            return false;
        }

        var body = line[2..];
        var (raw, outcome) = body switch
        {
            _ when body.StartsWith("Passed ", StringComparison.Ordinal) => ("Passed", TestOutcome.Passed),
            _ when body.StartsWith("Failed ", StringComparison.Ordinal) => ("Failed", TestOutcome.Failed),
            _ when body.StartsWith("Skipped ", StringComparison.Ordinal) => ("Skipped", TestOutcome.Skipped),
            _ => (null, TestOutcome.Unknown),
        };
        if (raw is null || !body.EndsWith(']'))
        {
            return false;
        }

        var open = body.LastIndexOf(" [", StringComparison.Ordinal);
        if (open <= raw.Length + 1)
        {
            return false;
        }

        var name = body[(raw.Length + 1)..open];
        pending = new Pending(name, outcome, raw, ParseDuration(body[(open + 2)..^1]));
        return true;
    }

    private static TimeSpan? ParseDuration(string text)
    {
        if (text == "< 1 ms")
        {
            return TimeSpan.Zero;
        }

        return text.EndsWith(" ms", StringComparison.Ordinal) && int.TryParse(text[..^3], NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
            ? TimeSpan.FromMilliseconds(ms)
            : null;
    }

    private sealed class Pending(string name, TestOutcome outcome, string raw, TimeSpan? duration)
    {
        private readonly StringBuilder _message = new();

        public bool InMessage { get; set; }

        public void AppendMessage(string line)
        {
            if (_message.Length >= TestResultReader.MaxMessageLength)
            {
                return;
            }

            if (_message.Length > 0)
            {
                _message.Append('\n');
            }

            _message.Append(line);
        }

        public TestCaseResult ToCase()
        {
            var message = _message.Length == 0 ? null : _message.ToString();
            if (message is { Length: > TestResultReader.MaxMessageLength })
            {
                message = message[..TestResultReader.MaxMessageLength];
            }

            return new TestCaseResult(name, outcome, duration, message, raw);
        }
    }
}
