using Gerris.Core.Results;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-126..G-128: definition, reference and implementation results normalize to locations with resolved targets.</summary>
[TestClass]
public sealed class LocationResultsTests
{
    private const string Range = """{"start":{"line":1,"character":0},"end":{"line":1,"character":4}}""";

    [TestMethod]
    public void Normalize_Null_ReturnsEmptyList()
    {
        var result = LocationResults.Normalize(ResultTestJson.Parse("null")).Value!;

        Assert.AreEqual(0, result.Locations.Count);
    }

    [TestMethod]
    public void Normalize_SingleLocation_ReturnsOneLocationWithoutSelection()
    {
        var json = ResultTestJson.Parse($$"""{"uri":"untitled:Scratch","range":{{Range}}}""");

        var location = LocationResults.Normalize(json).Value!.Locations[0];

        Assert.IsNull(location.SelectionRange);
        Assert.IsTrue(location.Target.IsExternal);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX)]
    public void Normalize_FileUriArray_ResolvesLocalPath()
    {
        var json = ResultTestJson.Parse($$"""[{"uri":"file:///tmp/gerris/a.cs","range":{{Range}}}]""");

        var location = LocationResults.Normalize(json).Value!.Locations[0];

        Assert.AreEqual("/tmp/gerris/a.cs", location.Target.FilePath?.Value);
        Assert.IsFalse(location.Target.IsExternal);
    }

    [TestMethod]
    public void Normalize_LocationLink_UsesTargetRangesAndOrigin()
    {
        var json = ResultTestJson.Parse($$"""
            [{"originSelectionRange":{{Range}},"targetUri":"untitled:T","targetRange":{{Range}},"targetSelectionRange":{{Range}}}]
            """);

        var location = LocationResults.Normalize(json).Value!.Locations[0];

        Assert.IsNotNull(location.SelectionRange);
        Assert.IsNotNull(location.OriginSelectionRange);
        Assert.AreEqual("untitled:T", location.Target.Uri.OriginalString);
    }

    [TestMethod]
    public void Normalize_ArrayWithMalformedItem_DropsItemAndCounts()
    {
        var json = ResultTestJson.Parse($$"""[{"uri":"untitled:A"},{"uri":"untitled:B","range":{{Range}}}]""");

        var result = LocationResults.Normalize(json).Value!;

        Assert.AreEqual(1, result.Locations.Count);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_UriNotAbsolute_DropsItem()
    {
        var json = ResultTestJson.Parse($$"""[{"uri":"relative/path","range":{{Range}}}]""");

        var result = LocationResults.Normalize(json).Value!;

        Assert.AreEqual(0, result.Locations.Count);
        Assert.AreEqual(1, result.DroppedItems);
    }

    [TestMethod]
    public void Normalize_NumberTopLevel_ReturnsProviderFailure()
    {
        var result = LocationResults.Normalize(ResultTestJson.Parse("42"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderFailure, result.Error!.Code);
    }
}
