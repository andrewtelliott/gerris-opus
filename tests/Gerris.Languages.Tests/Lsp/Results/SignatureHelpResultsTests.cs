using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-123: signature help keeps valid signatures and parameters, and remaps active indices to them.</summary>
[TestClass]
public sealed class SignatureHelpResultsTests
{
    [TestMethod]
    public void Normalize_OffsetParameterLabel_SlicesSignatureLabel()
    {
        var json = ResultTestJson.Parse("""
            {"signatures":[{"label":"f(a, b)","parameters":[{"label":[2,3]},{"label":[5,6]}]}]}
            """);

        var result = SignatureHelpResults.Normalize(json).Value!;

        Assert.AreEqual("a", result.Signatures[0].Parameters[0].Label);
        Assert.AreEqual("b", result.Signatures[0].Parameters[1].Label);
    }

    [TestMethod]
    public void Normalize_ParameterOffsetOutsideLabel_DropsParameter()
    {
        var json = ResultTestJson.Parse("""{"signatures":[{"label":"f(a)","parameters":[{"label":[2,99]},{"label":"ok"}]}]}""");

        var result = SignatureHelpResults.Normalize(json).Value!;

        Assert.AreEqual(1, result.Signatures[0].Parameters.Count);
        Assert.AreEqual("ok", result.Signatures[0].Parameters[0].Label);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_MalformedFirstSignatureAndActiveSignatureTwo_RemapsToKeptSignature()
    {
        var json = ResultTestJson.Parse("""
            {"signatures":[{"parameters":[]},{"label":"g"},{"label":"h"}],"activeSignature":2}
            """);

        var result = SignatureHelpResults.Normalize(json).Value!;

        Assert.AreEqual(2, result.Signatures.Count);
        Assert.AreEqual("h", result.Signatures[result.ActiveSignature].Label);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_ActiveSignatureOutOfRange_FallsBackToZero()
    {
        var json = ResultTestJson.Parse("""{"signatures":[{"label":"g"}],"activeSignature":7}""");

        Assert.AreEqual(0, SignatureHelpResults.Normalize(json).Value!.ActiveSignature);
    }

    [TestMethod]
    public void Normalize_SignatureActiveParameter_OverridesTopLevel()
    {
        var json = ResultTestJson.Parse("""
            {"signatures":[{"label":"f(a, b)","parameters":[{"label":"a"},{"label":"b"}],"activeParameter":1}],"activeParameter":0}
            """);

        Assert.AreEqual(1, SignatureHelpResults.Normalize(json).Value!.ActiveParameter);
    }

    [TestMethod]
    public void Normalize_ActiveParameterDropped_FallsBackToZero()
    {
        var json = ResultTestJson.Parse("""
            {"signatures":[{"label":"f","parameters":[{"label":[99,100]},{"label":"ok"}]}],"activeParameter":0}
            """);

        var result = SignatureHelpResults.Normalize(json).Value!;

        Assert.AreEqual(0, result.ActiveParameter);
    }

    [TestMethod]
    public void Normalize_MissingSignatures_ReturnsProviderFailure()
    {
        var result = SignatureHelpResults.Normalize(ResultTestJson.Parse("""{"activeSignature":0}"""));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }

    [TestMethod]
    public void Normalize_Null_ReturnsNull()
    {
        Assert.IsNull(SignatureHelpResults.Normalize(ResultTestJson.Parse("null")).Value);
    }
}
