using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Fixtures;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-035: loading with large-file safe mode, size refusal and binary detection.</summary>
[TestClass]
public sealed class DocumentLoaderTests
{
    private static readonly LoadLimits SmallLimits = new(LargeFileBytes: 1024, MaxFileBytes: 4096);

    [TestMethod]
    public void Load_OrdinaryFile_LoadsTextFormatAndStampInNormalMode()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText("src/app.cs", "class App\r\n{\r\n}\r\n");

        var loaded = DocumentLoader.Load(path, SmallLimits).Value;

        Assert.AreEqual(LoadMode.Normal, loaded.Mode);
        Assert.AreEqual("class App\r\n{\r\n}\r\n", loaded.Document.Snapshot.GetText());
        Assert.AreEqual(NewlineKind.CrLf, loaded.Document.Format.Newline);
        Assert.AreEqual(new FileInfo(path).Length, loaded.Stamp.Length);
    }

    [TestMethod]
    public void Load_AboveLargeFileThreshold_OpensInLargeFileSafeModeWithFullContent()
    {
        using var workspace = TempWorkspace.Create();
        var content = string.Concat(Enumerable.Repeat("0123456789abcdef\n", 150)); // 2,550 bytes
        var path = workspace.WriteText("big.log", content);

        var loaded = DocumentLoader.Load(path, SmallLimits).Value;

        Assert.AreEqual(LoadMode.LargeFile, loaded.Mode);
        Assert.AreEqual(content, loaded.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Load_AboveMaximum_RefusesWithExplicitLimitError()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteText("huge.txt", new string('x', 5000));

        var result = DocumentLoader.Load(path, SmallLimits);

        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "5,000 bytes");
        Assert.AreEqual("5000", result.Error.Details!["bytes"]);
    }

    [TestMethod]
    public void Load_BinaryContent_IsRefusedAsBinary()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteBytes("image.png", [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0x00, 0x00, 0x0D]);

        var result = DocumentLoader.Load(path, SmallLimits);

        Assert.AreEqual(ErrorCodes.Unsupported, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "binary");
    }

    [TestMethod]
    public void Load_Utf16WithBom_IsNotMistakenForBinary()
    {
        using var workspace = TempWorkspace.Create();
        var path = workspace.WriteBytes("utf16.txt", [0xFF, 0xFE, .. new UnicodeEncoding(false, false).GetBytes("hi there")]);

        var loaded = DocumentLoader.Load(path, SmallLimits).Value;

        Assert.AreEqual("hi there", loaded.Document.Snapshot.GetText());
        Assert.AreEqual(TextEncodingKind.Utf16LittleEndian, loaded.Document.Format.Encoding);
    }

    [TestMethod]
    public void Load_MissingFileOrDirectory_ReturnsExplicitErrors()
    {
        using var workspace = TempWorkspace.Create();
        workspace.CreateDirectory("folder");

        Assert.AreEqual(ErrorCodes.NotFound, DocumentLoader.Load(workspace.PathOf("nope.txt")).Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, DocumentLoader.Load(workspace.PathOf("folder")).Error!.Code);
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Load_100MiBFixtureWithDefaultLimits_OpensInLargeFileMode()
    {
        using var workspace = TempWorkspace.Create();
        FixtureGenerator.Generate(FixtureKind.LargeFile, workspace.PathOf("large"));

        var loaded = DocumentLoader.Load(workspace.PathOf("large/" + FixtureGenerator.LargeFileName)).Value;

        Assert.AreEqual(LoadMode.LargeFile, loaded.Mode);
        Assert.AreEqual((int)FixtureGenerator.LargeFileBytes, loaded.Document.Snapshot.Length);
        Assert.IsGreaterThan(1_000_000, loaded.Document.Snapshot.LineCount);
    }
}
