using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-210: build output normalised to file/line/severity/message; unknown output retained.</summary>
[TestClass]
public sealed class BuildDiagnosticsParserTests
{
    [TestMethod]
    public void Parse_MSBuildLineWithProject_ExtractsFileLineColumnCodeAndProject()
    {
        var entries = BuildOutputParser.Parse(
            @"  /src/App/Program.cs(12,5): error CS0103: The name 'x' does not exist [/src/App/App.csproj]");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.MSBuild, entry.Source);
        Assert.AreEqual(BuildDiagnosticSeverity.Error, entry.Severity);
        Assert.AreEqual("/src/App/Program.cs", entry.File);
        Assert.AreEqual(12, entry.Line);
        Assert.AreEqual(5, entry.Column);
        Assert.AreEqual("CS0103", entry.Code);
        Assert.AreEqual("The name 'x' does not exist", entry.Message);
        Assert.AreEqual("/src/App/App.csproj", entry.Project);
    }

    [TestMethod]
    public void Parse_MSBuildWarningWithoutPosition_ReturnsWarningWithFileOnly()
    {
        var entries = BuildOutputParser.Parse(@"/src/App/App.csproj : warning NU1603: Restore issue");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSeverity.Warning, entry.Severity);
        Assert.AreEqual("/src/App/App.csproj", entry.File);
        Assert.IsNull(entry.Line);
        Assert.AreEqual("NU1603", entry.Code);
        Assert.AreEqual("Restore issue", entry.Message);
    }

    [TestMethod]
    public void Parse_MSBuildToolLineWithoutFile_ReturnsErrorWithNoFile()
    {
        var entries = BuildOutputParser.Parse("MSBUILD : error MSB1009: Project file does not exist.");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.MSBuild, entry.Source);
        Assert.IsNull(entry.File);
        Assert.AreEqual("MSB1009", entry.Code);
        Assert.AreEqual("Project file does not exist.", entry.Message);
    }

    [TestMethod]
    public void Parse_TypeScriptParenthesisedLine_ReturnsTypeScriptSource()
    {
        var entries = BuildOutputParser.Parse("src/app.ts(7,13): error TS2322: Type 'string' is not assignable to type 'number'.");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.TypeScript, entry.Source);
        Assert.AreEqual("src/app.ts", entry.File);
        Assert.AreEqual(7, entry.Line);
        Assert.AreEqual(13, entry.Column);
        Assert.AreEqual("TS2322", entry.Code);
        Assert.IsNull(entry.Project);
    }

    [TestMethod]
    public void Parse_TypeScriptPrettyLine_ReturnsFileLineColumnAndCode()
    {
        var entries = BuildOutputParser.Parse("src/app.ts:7:13 - error TS2322: Type 'string' is not assignable to type 'number'.");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.TypeScript, entry.Source);
        Assert.AreEqual("src/app.ts", entry.File);
        Assert.AreEqual(7, entry.Line);
        Assert.AreEqual(13, entry.Column);
        Assert.AreEqual("TS2322", entry.Code);
    }

    [TestMethod]
    public void Parse_TypeScriptPrettyLineWithoutPosition_IsRetainedUnrecognized()
    {
        var entries = BuildOutputParser.Parse("Found 2 errors - error TS6053: File not found.");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.Unrecognized, entry.Source);
        Assert.IsNull(entry.Severity);
        Assert.AreEqual("Found 2 errors - error TS6053: File not found.", entry.Message);
    }

    [TestMethod]
    public void Parse_GccLine_ReturnsCompilerErrorWithPosition()
    {
        var entries = BuildOutputParser.Parse("src/main.c:10:5: error: expected ';' before '}' token");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.Compiler, entry.Source);
        Assert.AreEqual(BuildDiagnosticSeverity.Error, entry.Severity);
        Assert.AreEqual("src/main.c", entry.File);
        Assert.AreEqual(10, entry.Line);
        Assert.AreEqual(5, entry.Column);
        Assert.AreEqual("expected ';' before '}' token", entry.Message);
    }

    [TestMethod]
    public void Parse_ClangFatalErrorWithoutColumn_ReturnsErrorWithLineOnly()
    {
        var entries = BuildOutputParser.Parse("include/a.h:3: fatal error: 'missing.h' file not found");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.Compiler, entry.Source);
        Assert.AreEqual(BuildDiagnosticSeverity.Error, entry.Severity);
        Assert.AreEqual("include/a.h", entry.File);
        Assert.AreEqual(3, entry.Line);
        Assert.IsNull(entry.Column);
        Assert.AreEqual("'missing.h' file not found", entry.Message);
    }

    [TestMethod]
    public void Parse_CompilerWarningWithoutPosition_IsRetainedUnrecognized()
    {
        var entries = BuildOutputParser.Parse("cc: warning: unused option");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.Unrecognized, entry.Source);
        Assert.AreEqual("cc: warning: unused option", entry.Message);
    }

    [TestMethod]
    public void Parse_NpmErrorAndWarningLines_ReturnNpmDiagnostics()
    {
        var entries = BuildOutputParser.Parse(
            "npm ERR! code ELIFECYCLE\nnpm WARN config production Use `--omit=dev` instead.");

        Assert.HasCount(2, entries);
        Assert.AreEqual(BuildDiagnosticSource.Npm, entries[0].Source);
        Assert.AreEqual(BuildDiagnosticSeverity.Error, entries[0].Severity);
        Assert.AreEqual("ELIFECYCLE", entries[0].Code);
        Assert.AreEqual(BuildDiagnosticSource.Npm, entries[1].Source);
        Assert.AreEqual(BuildDiagnosticSeverity.Warning, entries[1].Severity);
        Assert.IsNull(entries[1].Code);
    }

    [TestMethod]
    public void Parse_NpmErrorPrefixLowercase_ReturnsErrorDiagnostic()
    {
        var entries = BuildOutputParser.Parse("npm error missing script: test");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.Npm, entry.Source);
        Assert.AreEqual(BuildDiagnosticSeverity.Error, entry.Severity);
        Assert.AreEqual("missing script: test", entry.Message);
    }

    [TestMethod]
    public void Parse_UnknownOutput_IsRetainedVerbatim()
    {
        var entries = BuildOutputParser.Parse("  Restored /src/App/App.csproj (in 2 ms).");

        var entry = Assert.ContainsSingle(entries);
        Assert.AreEqual(BuildDiagnosticSource.Unrecognized, entry.Source);
        Assert.IsNull(entry.Severity);
        Assert.AreEqual("  Restored /src/App/App.csproj (in 2 ms).", entry.Message);
    }

    [TestMethod]
    public void Parse_BlankLines_AreDropped()
    {
        var entries = BuildOutputParser.Parse("\n   \n\r\n");

        Assert.IsEmpty(entries);
    }

    [TestMethod]
    public void Parse_SameProblemPrintedTwice_ReturnsOnce()
    {
        const string line = "/src/App/Program.cs(12,5): error CS0103: The name 'x' does not exist [/src/App/App.csproj]";

        var entries = BuildOutputParser.Parse(line + "\n" + line + "\n");

        Assert.ContainsSingle(entries);
    }

    [TestMethod]
    public void Append_LineSplitAcrossChunks_JoinsBeforeClassifying()
    {
        var parser = new BuildOutputParser();

        Assert.IsEmpty(parser.Append("src/app.ts(7,13): err"));
        var entries = parser.Append("or TS2322: bad");
        Assert.IsEmpty(entries);

        var completed = parser.Complete();
        var entry = Assert.ContainsSingle(completed);
        Assert.AreEqual("TS2322", entry.Code);
        Assert.AreEqual("bad", entry.Message);
    }

    [TestMethod]
    public void Append_CarriageReturnLineFeedSplitBetweenChunks_EndsOneLine()
    {
        var parser = new BuildOutputParser();

        Assert.ContainsSingle(parser.Append("npm ERR! first\r"));
        Assert.IsEmpty(parser.Append("\nnpm ERR! second"));
        var last = parser.Complete();

        Assert.AreEqual("second", last[0].Message);
    }

    [TestMethod]
    public void Parse_OverlongLine_IsRetainedUnrecognizedAndTruncated()
    {
        var text = new string('x', BuildOutputParser.MaxLineLength + 100);

        var entry = Assert.ContainsSingle(BuildOutputParser.Parse(text));

        Assert.AreEqual(BuildDiagnosticSource.Unrecognized, entry.Source);
        Assert.AreEqual(BuildOutputParser.MaxLineLength + 1, entry.Message.Length);
        Assert.EndsWith("…", entry.Message);
    }

    [TestMethod]
    public void Append_MoreEntriesThanLimit_DropsExtraAndSetsTruncated()
    {
        var parser = new BuildOutputParser();
        var output = string.Concat(Enumerable.Range(0, BuildOutputParser.MaxEntries + 5).Select(i => $"line {i}\n"));

        var entries = new List<BuildDiagnostic>(parser.Append(output));
        entries.AddRange(parser.Complete());

        Assert.HasCount(BuildOutputParser.MaxEntries, entries);
        Assert.IsTrue(parser.Truncated);
    }

    [TestMethod]
    public void Parse_EmptyInput_ReturnsNoEntries()
    {
        Assert.IsEmpty(BuildOutputParser.Parse(string.Empty));
    }
}
