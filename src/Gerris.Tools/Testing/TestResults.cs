using System.Globalization;
using System.Xml;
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
public sealed record TestCaseResult(string Name, TestOutcome Outcome, TimeSpan? Duration, string? FailureMessage, string RawOutcome);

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
    /// <c>permission_denied</c>, plus any error <see cref="Parse(Stream, TestResultFormat, CancellationToken)"/> returns.
    /// </summary>
    public static OperationResult<IReadOnlyList<TestCaseResult>> ReadFile(string path, TestResultFormat format, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        try
        {
            if (new FileInfo(path).Length > MaxFileBytes)
            {
                return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.LimitExceeded, $"The test report is larger than {MaxFileBytes} bytes.");
            }

            using var stream = File.OpenRead(path);
            return Parse(stream, format, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return OperationError.FromException(exception);
        }
    }

    /// <summary>
    /// Parses a report from <paramref name="stream"/>. Errors: <c>invalid_argument</c> (malformed XML, including any DTD),
    /// <c>limit_exceeded</c> (more than <see cref="MaxCases"/> cases), <c>cancelled</c>.
    /// </summary>
    public static OperationResult<IReadOnlyList<TestCaseResult>> Parse(Stream stream, TestResultFormat format, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreWhitespace = true,
            CloseInput = false,
        };

        var cases = new List<TestCaseResult>();
        try
        {
            using var reader = XmlReader.Create(stream, settings);
            while (reader.Read())
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.Cancelled, "Reading the test report was cancelled.");
                }

                if (reader.NodeType != XmlNodeType.Element || !IsCaseElement(reader.LocalName, format))
                {
                    continue;
                }

                if (cases.Count == MaxCases)
                {
                    return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.LimitExceeded, $"The test report has more than {MaxCases} cases.");
                }

                using var element = reader.ReadSubtree();
                cases.Add(format == TestResultFormat.Trx ? ReadTrxCase(element) : ReadJUnitCase(element));
            }
        }
        catch (XmlException exception)
        {
            return OperationResult<IReadOnlyList<TestCaseResult>>.Failure(ErrorCodes.InvalidArgument, $"The test report is not valid XML: {exception.Message}");
        }

        return OperationResult.Success<IReadOnlyList<TestCaseResult>>(cases);
    }

    private static bool IsCaseElement(string localName, TestResultFormat format) =>
        format == TestResultFormat.Trx ? localName == "UnitTestResult" : localName == "testcase";

    private static TestCaseResult ReadTrxCase(XmlReader element)
    {
        element.Read(); // a subtree reader starts before its root element
        var name = element.GetAttribute("testName") ?? string.Empty;
        var rawOutcome = element.GetAttribute("outcome") ?? string.Empty;
        var duration = ParseTrxDuration(element.GetAttribute("duration"));
        string? message = null;

        while (element.Read())
        {
            if (element.NodeType == XmlNodeType.Element && element.LocalName == "Message")
            {
                message = Truncate(element.ReadElementContentAsString());
            }
        }

        return new TestCaseResult(name, MapTrxOutcome(rawOutcome), duration, message, rawOutcome);
    }

    private static TestCaseResult ReadJUnitCase(XmlReader element)
    {
        element.Read(); // a subtree reader starts before its root element
        var name = element.GetAttribute("name") ?? string.Empty;
        var classname = element.GetAttribute("classname");
        if (!string.IsNullOrEmpty(classname))
        {
            name = $"{classname}.{name}";
        }

        var duration = ParseJUnitTime(element.GetAttribute("time"));
        var outcome = TestOutcome.Passed;
        var rawOutcome = "passed";
        string? message = null;

        while (element.Read())
        {
            if (element.NodeType != XmlNodeType.Element)
            {
                continue;
            }

            switch (element.LocalName)
            {
                case "failure" or "error" when outcome != TestOutcome.Failed:
                    outcome = TestOutcome.Failed;
                    rawOutcome = "failed";
                    message = Truncate(element.GetAttribute("message") ?? element.ReadElementContentAsString());
                    break;
                case "skipped" when outcome == TestOutcome.Passed:
                    outcome = TestOutcome.Skipped;
                    rawOutcome = "skipped";
                    break;
            }
        }

        return new TestCaseResult(name, outcome, duration, message, rawOutcome);
    }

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

    private static string? Truncate(string? text) =>
        text is null || text.Length <= MaxMessageLength ? text : text[..MaxMessageLength];
}
