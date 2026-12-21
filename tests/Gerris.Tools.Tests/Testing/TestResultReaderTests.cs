using System.Text;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;
using Gerris.Tools.Testing;

namespace Gerris.Tools.Tests.Testing;

/// <summary>
/// G-220: TRX and JUnit result fixtures map to pass/fail/skip, duration and failure message. The first two TRX rows are
/// copied from <c>dotnet test --logger trx</c> output; the failed, skipped and DataRow shapes are in the real
/// fixture <c>Fixtures/dotnet-test-failing.trx</c>. The nested <c>InnerResults</c> rows, the inconclusive row and all
/// JUnit documents are hand-shaped to the documented schemas because no producer for them was available.
/// </summary>
[TestClass]
public sealed class TestResultReaderTests
{
    private const string TrxDocument = """
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun id="bd672e40-e017-4ab0-b7c0-ee2dfbae6099" name="@Mac 2026-12-21 15:40:51" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult executionId="3d9c6e08-c4de-4262-9010-d385ba87e4be" testName="Discover_CancelledOrInvalidLimit_ReturnsTypedErrors" computerName="Mac" duration="00:00:00.2395708" outcome="Passed" testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d" />
            <UnitTestResult executionId="2a0ccdb0-31c9-4239-915e-45ef06810c26" testName="Discover_NestedWorkspace_FindsEveryProjectAndNothingInIgnoredFolders" computerName="Mac" duration="00:00:00.2978352" outcome="Passed" testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d" />
            <UnitTestResult executionId="0f1e2d3c-0000-4000-8000-000000000001" testName="Parse_FailedCase_CarriesMessage" computerName="Mac" duration="00:00:01.5000000" outcome="Failed" testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d">
              <Output>
                <ErrorInfo>
                  <Message>Assert.AreEqual failed. Expected:&lt;1&gt;. Actual:&lt;2&gt;.</Message>
                  <StackTrace>at Sample.Tests.Parse_FailedCase_CarriesMessage()</StackTrace>
                </ErrorInfo>
              </Output>
            </UnitTestResult>
            <UnitTestResult executionId="0f1e2d3c-0000-4000-8000-000000000002" testName="Parse_NotExecutedCase_IsSkipped" computerName="Mac" duration="00:00:00" outcome="NotExecuted" testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d" />
            <UnitTestResult executionId="0f1e2d3c-0000-4000-8000-000000000003" testName="Parse_InconclusiveCase_IsUnknown" computerName="Mac" duration="00:00:00.0100000" outcome="Inconclusive" testListId="8c84fa94-04c1-424b-9868-57a2d4851a1d" />
          </Results>
        </TestRun>
        """;

    private const string JUnitDocument = """
        <?xml version="1.0" encoding="UTF-8"?>
        <testsuites>
          <testsuite name="Suite" tests="4">
            <testcase name="Passes" classname="Sample.Tests" time="0.25" />
            <testcase name="FailsWithAttribute" classname="Sample.Tests" time="1.5">
              <failure message="expected 1 but was 2" type="AssertionError">stack trace text</failure>
            </testcase>
            <testcase name="ErrorsWithText" time="0.5">
              <error type="System.IO.IOException">disk gone</error>
            </testcase>
            <testcase name="Skipped" classname="Sample.Tests" time="0">
              <skipped />
            </testcase>
          </testsuite>
        </testsuites>
        """;

    [TestMethod]
    public void Parse_TrxRealPassedRows_MapsPassedWithDuration()
    {
        var cases = Parse(TrxDocument, TestResultFormat.Trx);

        var passed = cases[0];
        Assert.AreEqual("Discover_CancelledOrInvalidLimit_ReturnsTypedErrors", passed.Name);
        Assert.AreEqual(TestOutcome.Passed, passed.Outcome);
        Assert.AreEqual(TimeSpan.FromTicks(2_395_708), passed.Duration);
        Assert.IsNull(passed.FailureMessage);
        Assert.AreEqual("Passed", passed.RawOutcome);
    }

    [TestMethod]
    public void Parse_TrxFailedRow_MapsFailedWithErrorInfoMessage()
    {
        var failed = Parse(TrxDocument, TestResultFormat.Trx)[2];

        Assert.AreEqual(TestOutcome.Failed, failed.Outcome);
        Assert.AreEqual("Assert.AreEqual failed. Expected:<1>. Actual:<2>.", failed.FailureMessage);
        Assert.AreEqual(TimeSpan.FromSeconds(1.5), failed.Duration);
    }

    [TestMethod]
    public void Parse_TrxNotExecutedRow_MapsSkipped()
    {
        var skipped = Parse(TrxDocument, TestResultFormat.Trx)[3];

        Assert.AreEqual(TestOutcome.Skipped, skipped.Outcome);
        Assert.AreEqual("NotExecuted", skipped.RawOutcome);
    }

    [TestMethod]
    public void Parse_TrxUnmappedOutcome_MapsUnknownAndKeepsRawOutcome()
    {
        var inconclusive = Parse(TrxDocument, TestResultFormat.Trx)[4];

        Assert.AreEqual(TestOutcome.Unknown, inconclusive.Outcome);
        Assert.AreEqual("Inconclusive", inconclusive.RawOutcome);
    }

    [TestMethod]
    public void Parse_JUnitDocument_MapsPassFailSkipAndMessages()
    {
        var cases = Parse(JUnitDocument, TestResultFormat.JUnit);

        Assert.AreEqual("Sample.Tests.Passes", cases[0].Name);
        Assert.AreEqual(TestOutcome.Passed, cases[0].Outcome);
        Assert.AreEqual(TimeSpan.FromSeconds(0.25), cases[0].Duration);

        Assert.AreEqual(TestOutcome.Failed, cases[1].Outcome);
        Assert.AreEqual("expected 1 but was 2", cases[1].FailureMessage);

        Assert.AreEqual("ErrorsWithText", cases[2].Name, "A case without a classname keeps its bare name.");
        Assert.AreEqual(TestOutcome.Failed, cases[2].Outcome);
        Assert.AreEqual("disk gone", cases[2].FailureMessage);

        Assert.AreEqual(TestOutcome.Skipped, cases[3].Outcome);
        Assert.IsNull(cases[3].FailureMessage);
    }

    [TestMethod]
    public void Parse_InvalidOrNegativeDuration_ReturnsNullDuration()
    {
        var trx = """
            <TestRun><Results>
              <UnitTestResult testName="A" outcome="Passed" duration="soon" />
              <UnitTestResult testName="B" outcome="Passed" duration="-00:00:01" />
            </Results></TestRun>
            """;
        var junit = """<testsuite><testcase name="C" time="NaN" /></testsuite>""";

        var fromTrx = Parse(trx, TestResultFormat.Trx);
        var fromJUnit = Parse(junit, TestResultFormat.JUnit);

        Assert.IsNull(fromTrx[0].Duration);
        Assert.IsNull(fromTrx[1].Duration);
        Assert.IsNull(fromJUnit[0].Duration);
    }

    [TestMethod]
    public void Parse_LongFailureMessage_IsTruncated()
    {
        var longMessage = new string('x', TestResultReader.MaxMessageLength + 100);
        var document = $"<testsuite><testcase name=\"Long\"><failure message=\"{longMessage}\" /></testcase></testsuite>";

        var message = Parse(document, TestResultFormat.JUnit).Single().FailureMessage;

        Assert.AreEqual(TestResultReader.MaxMessageLength, message!.Length);
    }

    [TestMethod]
    public void Parse_TooManyCases_ReturnsLimitExceeded()
    {
        var builder = new StringBuilder("<testsuite>");
        for (var index = 0; index <= TestResultReader.MaxCases; index++)
        {
            builder.Append("<testcase name=\"c\" />");
        }

        builder.Append("</testsuite>");
        var result = ParseResult(builder.ToString(), TestResultFormat.JUnit);

        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error?.Code);
    }

    [TestMethod]
    public void Parse_MalformedXmlOrDoctype_ReturnsInvalidArgument()
    {
        var malformed = ParseResult("<testsuite><testcase name='x'>", TestResultFormat.JUnit);
        var withDoctype = ParseResult("<!DOCTYPE testsuite [<!ENTITY e SYSTEM \"file:///etc/passwd\">]><testsuite/>", TestResultFormat.JUnit);

        Assert.AreEqual(ErrorCodes.InvalidArgument, malformed.Error?.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, withDoctype.Error?.Code);
    }

    [TestMethod]
    public void Parse_CancelledToken_ReturnsCancelled()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(JUnitDocument));

        var result = TestResultReader.Parse(stream, TestResultFormat.JUnit, cancellation.Token);

        Assert.AreEqual(ErrorCodes.Cancelled, result.Error?.Code);
    }

    [TestMethod]
    public void ReadFile_TrxOnDisk_ReturnsCasesFromFile()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("results/run.trx", TrxDocument);

        var cases = TestResultReader.ReadFile(temp.PathOf("results/run.trx"), TestResultFormat.Trx).Value;

        Assert.AreEqual(5, cases.Count);
        Assert.AreEqual(TestOutcome.Failed, cases[2].Outcome);
    }

    [TestMethod]
    public void ReadFile_FailedCaseStackFrameInWorkspace_ReturnsFileAndLine()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("Tests/Sample.cs", "// sample\n");
        workspace.WriteText("results/run.trx", FailedTrx($"   at Sample.Tests.Parse() in {workspace.PathOf("Tests/Sample.cs")}:line 12"));

        var cases = TestResultReader.ReadFile(workspace.PathOf("results/run.trx"), TestResultFormat.Trx, workspace: WorkspaceRoot.Open(workspace.Root).Value).Value;

        Assert.AreEqual(workspace.PathOf("Tests/Sample.cs"), cases[0].File);
        Assert.AreEqual(12, cases[0].Line);
    }

    [TestMethod]
    public void ReadFile_FirstFrameOutsideWorkspace_UsesFirstFrameInside()
    {
        using var workspace = TempWorkspace.Create();
        using var outside = TempWorkspace.Create();
        outside.WriteText("Lib.cs", "// outside\n");
        workspace.WriteText("Tests/Sample.cs", "// sample\n");
        var stack = $"   at Lib.Call() in {outside.PathOf("Lib.cs")}:line 3\n   at Sample.Tests.Parse() in {workspace.PathOf("Tests/Sample.cs")}:line 7";
        workspace.WriteText("results/run.trx", FailedTrx(stack));

        var cases = TestResultReader.ReadFile(workspace.PathOf("results/run.trx"), TestResultFormat.Trx, workspace: WorkspaceRoot.Open(workspace.Root).Value).Value;

        Assert.AreEqual(workspace.PathOf("Tests/Sample.cs"), cases[0].File);
        Assert.AreEqual(7, cases[0].Line);
    }

    [TestMethod]
    public void ReadFile_FrameFileMissing_LeavesLocationNull()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("results/run.trx", FailedTrx($"   at Sample.Tests.Parse() in {workspace.PathOf("Tests/Gone.cs")}:line 4"));

        var cases = TestResultReader.ReadFile(workspace.PathOf("results/run.trx"), TestResultFormat.Trx, workspace: WorkspaceRoot.Open(workspace.Root).Value).Value;

        Assert.IsNull(cases[0].File);
        Assert.IsNull(cases[0].Line);
    }

    [TestMethod]
    public void ReadFile_NoWorkspaceGiven_LeavesLocationNull()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("Tests/Sample.cs", "// sample\n");
        workspace.WriteText("results/run.trx", FailedTrx($"   at Sample.Tests.Parse() in {workspace.PathOf("Tests/Sample.cs")}:line 12"));

        var cases = TestResultReader.ReadFile(workspace.PathOf("results/run.trx"), TestResultFormat.Trx).Value;

        Assert.IsNull(cases[0].File);
        Assert.IsNull(cases[0].Line);
    }

    [TestMethod]
    public void ReadFile_MissingFile_ReturnsNotFound()
    {
        using var temp = TempWorkspace.Create();

        var result = TestResultReader.ReadFile(temp.PathOf("absent.trx"), TestResultFormat.Trx);

        Assert.AreEqual(ErrorCodes.NotFound, result.Error?.Code);
    }

    [TestMethod]
    public void Parse_TrxTextMessagesOnPassingRow_IsNotAFailureMessage()
    {
        var trx = """
            <TestRun><Results>
              <UnitTestResult testName="Logs" outcome="Passed" duration="00:00:00.1">
                <Output>
                  <TextMessages><Message>informational output</Message></TextMessages>
                </Output>
              </UnitTestResult>
            </Results></TestRun>
            """;

        var passed = Parse(trx, TestResultFormat.Trx).Single();

        Assert.AreEqual(TestOutcome.Passed, passed.Outcome);
        Assert.IsNull(passed.FailureMessage);
    }

    [TestMethod]
    public void Parse_TrxDataDrivenRow_ReturnsInnerRowsAndNotTheParent()
    {
        var trx = """
            <TestRun><Results>
              <UnitTestResult testName="Adds" outcome="Failed" duration="00:00:00.5">
                <Output><ErrorInfo><Message>parent summary</Message></ErrorInfo></Output>
                <InnerResults>
                  <UnitTestResult testName="Adds (1,2)" outcome="Passed" duration="00:00:00.1" />
                  <UnitTestResult testName="Adds (2,2)" outcome="Failed" duration="00:00:00.2">
                    <Output><ErrorInfo><Message>expected 4</Message></ErrorInfo></Output>
                  </UnitTestResult>
                </InnerResults>
              </UnitTestResult>
            </Results></TestRun>
            """;

        var cases = Parse(trx, TestResultFormat.Trx);

        Assert.AreEqual(2, cases.Count);
        Assert.AreEqual("Adds (1,2)", cases[0].Name);
        Assert.AreEqual(TestOutcome.Passed, cases[0].Outcome);
        Assert.AreEqual("Adds (2,2)", cases[1].Name);
        Assert.AreEqual(TestOutcome.Failed, cases[1].Outcome);
        Assert.AreEqual("expected 4", cases[1].FailureMessage);
    }

    [TestMethod]
    public void Parse_JUnitFailureWithChildElements_KeepsTextAndFollowingCase()
    {
        var junit = """
            <testsuite>
              <testcase name="Broken" time="0.1">
                <failure><![CDATA[boom]]><detail>stack line</detail></failure>
              </testcase>
              <testcase name="Next" time="0.2" />
            </testsuite>
            """;

        var cases = Parse(junit, TestResultFormat.JUnit);

        Assert.AreEqual(2, cases.Count);
        Assert.AreEqual("boom", cases[0].FailureMessage);
        Assert.AreEqual("Next", cases[1].Name);
        Assert.AreEqual(TestOutcome.Passed, cases[1].Outcome);
    }

    [TestMethod]
    public void Parse_JUnitEmptyMessageAttribute_FallsBackToElementText()
    {
        var junit = """<testsuite><testcase name="Empty"><failure message="">from text</failure></testcase></testsuite>""";

        Assert.AreEqual("from text", Parse(junit, TestResultFormat.JUnit).Single().FailureMessage);
    }

    [TestMethod]
    public void ReadFile_RealFailingDotnetTestTrx_MapsFailedSkippedAndDataRows()
    {
        var path = Path.Combine(RepoPaths.Root, "tests", "Gerris.Tools.Tests", "Testing", "Fixtures", "dotnet-test-failing.trx");

        var cases = TestResultReader.ReadFile(path, TestResultFormat.Trx).Value;
        var byName = cases.ToDictionary(c => c.Name);

        Assert.AreEqual(5, cases.Count);
        Assert.AreEqual(2, cases.Count(c => c.Outcome == TestOutcome.Failed));
        Assert.AreEqual(2, cases.Count(c => c.Outcome == TestOutcome.Passed));
        Assert.AreEqual(TestOutcome.Skipped, byName["Skipped_Ignored"].Outcome);
        Assert.AreEqual("not yet", byName["Skipped_Ignored"].FailureMessage);
        Assert.IsNull(byName["Passes_WithOutput"].FailureMessage);
        Assert.AreEqual(TimeSpan.FromTicks(91785), byName["Passes_WithOutput"].Duration);
        StringAssert.Contains(byName["Fails_WithMessage"].FailureMessage, "expected one");
        StringAssert.Contains(byName["Adds_DataDriven (2,2,5)"].FailureMessage, "expected: 5");
        Assert.AreEqual(TestOutcome.Passed, byName["Adds_DataDriven (1,2,3)"].Outcome);
    }

    private static string FailedTrx(string stackTrace) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
          <Results>
            <UnitTestResult testName="Parse_Fails" duration="00:00:01" outcome="Failed">
              <Output>
                <ErrorInfo>
                  <Message>boom</Message>
                  <StackTrace>{stackTrace}</StackTrace>
                </ErrorInfo>
              </Output>
            </UnitTestResult>
          </Results>
        </TestRun>
        """;

    private static IReadOnlyList<TestCaseResult> Parse(string document, TestResultFormat format)
    {
        return ParseResult(document, format).Value;
    }

    private static OperationResult<IReadOnlyList<TestCaseResult>> ParseResult(string document, TestResultFormat format)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(document));
        return TestResultReader.Parse(stream, format);
    }
}
