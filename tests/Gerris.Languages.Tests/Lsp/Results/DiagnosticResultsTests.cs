using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-124: publishDiagnostics params normalize to diagnostics with severity, code and related information.</summary>
[TestClass]
public sealed class DiagnosticResultsTests
{
    private const string Range = """{"start":{"line":0,"character":0},"end":{"line":0,"character":1}}""";

    [TestMethod]
    public void Normalize_NumericCode_IsStoredAsText()
    {
        var json = ResultTestJson.Parse($$"""{"uri":"untitled:D","diagnostics":[{"range":{{Range}},"message":"m","code":1002}]}""");

        var diagnostic = DiagnosticResults.Normalize(json).Value!.Diagnostics[0];

        Assert.AreEqual("1002", diagnostic.Code);
    }

    [TestMethod]
    public void Normalize_SeverityOmitted_DefaultsToError()
    {
        var json = ResultTestJson.Parse($$"""{"uri":"untitled:D","diagnostics":[{"range":{{Range}},"message":"m"}]}""");

        Assert.AreEqual(1, DiagnosticResults.Normalize(json).Value!.Diagnostics[0].Severity);
    }

    [TestMethod]
    public void Normalize_SeverityOutOfRange_DropsDiagnostic()
    {
        var json = ResultTestJson.Parse($$"""{"uri":"untitled:D","diagnostics":[{"range":{{Range}},"message":"m","severity":9}]}""");

        var result = DiagnosticResults.Normalize(json).Value!;

        Assert.AreEqual(0, result.Diagnostics.Count);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_RelatedInformation_IsKept()
    {
        var json = ResultTestJson.Parse($$"""
            {"uri":"untitled:D","version":4,"diagnostics":[{"range":{{Range}},"message":"m","source":"lint",
              "relatedInformation":[{"location":{"uri":"untitled:R","range":{{Range}}},"message":"see here"}]}]}
            """);

        var result = DiagnosticResults.Normalize(json).Value!;
        var diagnostic = result.Diagnostics[0];

        Assert.AreEqual(4, result.Version);
        Assert.AreEqual("lint", diagnostic.Source);
        Assert.AreEqual("see here", diagnostic.RelatedInformation[0].Message);
    }

    [TestMethod]
    public void Normalize_MissingUri_ReturnsProviderFailure()
    {
        var result = DiagnosticResults.Normalize(ResultTestJson.Parse($$"""{"diagnostics":[{"range":{{Range}},"message":"m"}]}"""));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }

    [TestMethod]
    public void Normalize_ItemWithoutMessage_DropsOnlyThatDiagnostic()
    {
        var json = ResultTestJson.Parse($$"""{"uri":"untitled:D","diagnostics":[{"range":{{Range}}},{"range":{{Range}},"message":"ok"}]}""");

        var result = DiagnosticResults.Normalize(json).Value!;

        Assert.AreEqual("ok", result.Diagnostics[0].Message);
        Assert.AreEqual(1, result.DroppedItems);
    }
}
