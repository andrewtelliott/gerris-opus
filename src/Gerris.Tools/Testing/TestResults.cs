using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Gerris.Core.Paths;
using Gerris.Core.Results;

namespace Gerris.Tools.Testing;

/// <summary>The normalised outcome of one test case.</summary>
public enum TestOutcome
{
    /// <summary>The case passed.</summary>
    Passed,

    /// <summary>The case failed or errored.</summary>
    Failed,

    /// <summary>The case was skipped, not run or ignored.</summary>
    Skipped,

    /// <summary>The report used an outcome this reader does not map (for example <c>inconclusive</c>).</summary>
    Unknown,
}

/// <summary>A test report format the reader understands.</summary>
public enum TestResultFormat
{
    /// <summary>Visual Studio / <c>dotnet test --logger trx</c> results (<c>UnitTestResult</c> elements).</summary>
    Trx,

    /// <summary>JUnit XML (<c>testcase</c> elements), as written by most runners configured for CI.</summary>
    JUnit,
}

/// <summary>One test case from a report.</summary>
/// <param name="Name">The test name; JUnit cases are prefixed with their <c>classname</c> when one is present.</param>
/// <param name="Outcome">The normalised outcome.</param>
/// <param name="Duration">How long the case took, or null when the report has no valid duration.</param>
/// <param name="FailureMessage">The failure or error message, truncated to <see cref="TestResultReader.MaxMessageLength"/> characters; null when there is none.</param>
/// <param name="RawOutcome">The outcome as the report wrote it (TRX <c>outcome</c> attribute, or <c>failed</c>, <c>skipped</c> or <c>passed</c> for JUnit).</param>
/// <param name="File">For a failed TRX case, the first stack frame's source file that exists inside the workspace given to the reader; null otherwise.</param>
/// <param name="Line">The line of <paramref name="File"/> in that stack frame; null when <paramref name="File"/> is null.</param>
public sealed record TestCaseResult(string Name, TestOutcome Outcome, TimeSpan? Duration, string? FailureMessage, string RawOutcome, string? File = null, int? Line = null);

/// <summary>
/// Reads TRX and JUnit XML test reports into normalised <see cref="TestCaseResult"/> values. Parsing streams with
/// <see cref="XmlReader"/>; DTDs are prohibited and external entities are never resolved.
/// </summary>
public static class TestResultReader
{
    /// <summary>Largest report read from a file.</summary>
    public const int MaxFileBytes = 16 * 1024 * 1024;

    /// <summary>Bound on the number of cases returned.</summary>
    public const int MaxCases = 10_000;

    /// <summary>Bound on a failure message's length, in characters.</summary>
    public const int MaxMessageLength = 8192;

    /// <summary>
    /// Reads a report file. Errors: <c>limit_exceeded</c> (file larger than <see cref="MaxFileBytes"/>), <c>not_found</c>,
    /// <c>permission_denied</c>, plus any error <see cref="Parse(Stream, TestResultFormat, CancellationToken, WorkspaceRoot?)"/> returns.
    /// </summary>
    public static OperationResult<IReadOnlyList<TestCaseResult>> ReadFile(string path, TestResultFormat format, CancellationToken cancellationToken = default, WorkspaceRoot? workspace = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.LimitExceeded, $"The test report is larger than {MaxFileBytes} bytes.");
            }

            using var stream = File.OpenRead(path);
            return Parse(stream, format, cancellationToken, workspace);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationError.FromException(exception);
        }
    }

    /// <summary>
    /// Parses a report from <paramref name="stream"/>. A TRX row that contains nested rows (data-driven tests in
    /// <c>InnerResults</c>) is not returned itself; its inner rows are. Errors: <c>invalid_argument</c> (malformed XML,
    /// including any DTD), <c>limit_exceeded</c> (more than <see cref="MaxCases"/> cases), <c>cancelled</c>.
    /// </summary>
    public static OperationResult<IReadOnlyList<TestCaseResult>> Parse(Stream stream, TestResultFormat format, CancellationToken cancellationToken = default, WorkspaceRoot? workspace = null)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true,
            CloseInput = false,
        };

        var walker = new ReportWalker(format, workspace);
        try
        {
            using var reader = XmlReader.Create(stream, settings);
            while (reader.Read())
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.Cancelled, "Reading the test report was cancelled.");
                }

                switch (reader.NodeType)
                {
                    case XmlNodeType.Element:
                        walker.Start(reader);
                        if (reader.IsEmptyElement && !walker.End(reader.Depth))
                        {
                            return LimitExceeded();
                        }

                        break;
                    case XmlNodeType.EndElement:
                        if (!walker.End(reader.Depth))
                        {
                            return LimitExceeded();
                        }

                        break;
                    case XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace:
                        walker.Text(reader.Value, reader.Depth);
                        break;
                }
            }
        }
        catch (XmlException exception)
        {
            return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.InvalidArgument, $"The test report is not valid XML: {exception.Message}");
        }

        return OperationResult.Success<IReadOnlyList<TestCaseResult>>(walker.Cases);
    }

    private static OperationResult<IReadOnlyList<TestCaseResult>> LimitExceeded() =>
        OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.LimitExceeded, $"The test report has more than {MaxCases} cases.");

    private static TestOutcome MapTrxOutcome(string outcome) => outcome switch
    {
        "Passed" => TestOutcome.Passed,
        "Failed" or "Error" or "Timeout" or "Aborted" => TestOutcome.Failed,
        "NotExecuted" or "Skipped" or "Disconnected" or "Warning" => TestOutcome.Skipped,
        _ => TestOutcome.Unknown,
    };

    private static TimeSpan? ParseTrxDuration(string? text) =>
        text is not null && TimeSpan.TryParse(text, CultureInfo.InvariantCulture, out var duration) && duration >= TimeSpan.Zero
            ? duration
            : null;

    private static TimeSpan? ParseJUnitTime(string? text) =>
        text is not null
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
        && double.IsFinite(seconds)
        && seconds >= 0
            ? TimeSpan.FromSeconds(seconds)
            : null;

    /// <summary>Trimmed text, or null when it is missing or blank.</summary>
    private static string? Nonempty(string? text) =>
        string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    private static string? Truncate(string? text) =>
        text is null || text.Length <= MaxMessageLength ? text : text[..MaxMessageLength];

    /// <summary>
    /// Single forward pass over the report. Open cases are kept on a stack keyed by element depth, so a TRX row's own
    /// <c>Output</c> is never confused with a nested row's, and text is collected only from the element that owns it.
    /// </summary>
    private sealed class ReportWalker(TestResultFormat format, WorkspaceRoot? workspace)
    {
        private static readonly Regex StackFrame = new(@" in (?<file>.+?):line (?<line>\d+)");

        private readonly List<CaseFrame> _open = [];
        private CaseFrame? _textOwner;
        private int _textDepth;
        private StringBuilder? _text;
        private bool _textIsStack;

        public List<TestCaseResult> Cases { get; } = [];

        public void Start(XmlReader reader)
        {
            if (format == TestResultFormat.Trx)
            {
                StartTrx(reader);
            }
            else
            {
                StartJUnit(reader);
            }
        }

        /// <summary>Returns false when the case bound is exceeded.</summary>
        public bool End(int depth)
        {
            if (_textOwner is not null && depth == _textDepth)
            {
                var text = _text?.ToString();
                if (_textIsStack)
                {
                    _textOwner.StackTrace = text;
                }
                else
                {
                    _textOwner.Collected = text;
                }

                _textOwner = null;
                _text = null;
            }

            if (_open.Count == 0)
            {
                return true;
            }

            var top = _open[^1];
            if (depth == top.Depth + 2)
            {
                top.InErrorInfo = false;
            }

            if (depth != top.Depth)
            {
                return true;
            }

            _open.RemoveAt(_open.Count - 1);
            if (_open.Count > 0)
            {
                _open[^1].HasNestedRows = true;
            }

            // A row with nested rows stands for its inner rows, which are emitted on their own.
            return top.HasNestedRows || Emit(top);
        }

        public void Text(string value, int depth)
        {
            if (_text is null || depth != _textDepth + 1)
            {
                return;
            }

            var room = MaxMessageLength - _text.Length;
            if (room > 0)
            {
                _text.Append(value, 0, Math.Min(room, value.Length));
            }
        }

        private void StartTrx(XmlReader reader)
        {
            var depth = reader.Depth;
            if (reader.LocalName == "UnitTestResult")
            {
                var raw = reader.GetAttribute("outcome") ?? string.Empty;
                _open.Add(new CaseFrame(depth, reader.GetAttribute("testName") ?? string.Empty, MapTrxOutcome(raw), ParseTrxDuration(reader.GetAttribute("duration")), raw));
                return;
            }

            if (_open.Count == 0)
            {
                return;
            }

            var top = _open[^1];
            if (reader.LocalName == "ErrorInfo" && depth == top.Depth + 2)
            {
                top.InErrorInfo = true;
            }
            else if (reader.LocalName == "Message" && depth == top.Depth + 3 && top.InErrorInfo)
            {
                // Only Output/ErrorInfo/Message is a failure message; TextMessages hold test output for passing runs too.
                BeginText(top, depth);
            }
            else if (reader.LocalName == "StackTrace" && depth == top.Depth + 3 && top.InErrorInfo)
            {
                BeginText(top, depth, stack: true);
            }
        }

        private void StartJUnit(XmlReader reader)
        {
            var depth = reader.Depth;
            if (reader.LocalName == "testcase")
            {
                var name = reader.GetAttribute("name") ?? string.Empty;
                var classname = reader.GetAttribute("classname");
                if (!string.IsNullOrEmpty(classname))
                {
                    name = $"{classname}.{name}";
                }

                _open.Add(new CaseFrame(depth, name, TestOutcome.Passed, ParseJUnitTime(reader.GetAttribute("time")), "passed"));
                return;
            }

            if (_open.Count == 0 || depth != _open[^1].Depth + 1)
            {
                return;
            }

            var top = _open[^1];
            switch (reader.LocalName)
            {
                case "failure" or "error" when top.Outcome != TestOutcome.Failed:
                    top.Outcome = TestOutcome.Failed;
                    top.RawOutcome = "failed";
                    top.MessageAttribute = reader.GetAttribute("message");
                    BeginText(top, depth);
                    break;
                case "skipped" when top.Outcome == TestOutcome.Passed:
                    top.Outcome = TestOutcome.Skipped;
                    top.RawOutcome = "skipped";
                    break;
            }
        }

        private void BeginText(CaseFrame owner, int depth, bool stack = false)
        {
            if (_textOwner is not null)
            {
                return;
            }

            _textOwner = owner;
            _textDepth = depth;
            _textIsStack = stack;
            _text = new StringBuilder();
        }

        /// <summary>The first stack frame (<c>in path:line N</c>) whose file exists inside the workspace; none when there is no workspace or no such frame.</summary>
        private (string? File, int? Line) Location(string? stack)
        {
            if (workspace is null || stack is null)
            {
                return (null, null);
            }

            foreach (Match frame in StackFrame.Matches(stack))
            {
                var file = frame.Groups["file"].Value;
                if (File.Exists(file) && workspace.Contains(file)
                    && int.TryParse(frame.Groups["line"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var line))
                {
                    return (file, line);
                }
            }

            return (null, null);
        }

        private bool Emit(CaseFrame frame)
        {
            if (Cases.Count == MaxCases)
            {
                return false;
            }

            var message = Nonempty(frame.MessageAttribute) ?? Nonempty(frame.Collected);
            var (file, line) = Location(frame.StackTrace);
            Cases.Add(new TestCaseResult(frame.Name, frame.Outcome, frame.Duration, Truncate(message), frame.RawOutcome, file, line));
            return true;
        }
    }

    /// <summary>A case element whose children are still being read.</summary>
    private sealed class CaseFrame(int depth, string name, TestOutcome outcome, TimeSpan? duration, string rawOutcome)
    {
        public int Depth { get; } = depth;

        public string Name { get; } = name;

        public TestOutcome Outcome { get; set; } = outcome;

        public TimeSpan? Duration { get; } = duration;

        public string RawOutcome { get; set; } = rawOutcome;

        /// <summary>The <c>message</c> attribute of a JUnit failure; preferred over <see cref="Collected"/> when non-blank.</summary>
        public string? MessageAttribute { get; set; }

        /// <summary>Direct text of the message element (TRX <c>Message</c>, JUnit <c>failure</c>/<c>error</c>).</summary>
        public string? Collected { get; set; }

        public bool InErrorInfo { get; set; }

        /// <summary>The text of the <c>StackTrace</c> element of a failed TRX case, bounded like the message.</summary>
        public string? StackTrace { get; set; }

        public bool HasNestedRows { get; set; }
    }
}
