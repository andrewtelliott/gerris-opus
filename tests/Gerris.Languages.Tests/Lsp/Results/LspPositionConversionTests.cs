using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.Languages.Lsp.Results;

namespace Gerris.Languages.Tests.Lsp.Results;

/// <summary>G-122/G-127 support: LSP positions map to snapshot offsets with spec clamping in each encoding.</summary>
[TestClass]
public sealed class LspPositionConversionTests
{
    // "a😀b" is one line: 4 UTF-16 units, 3 code points, 6 UTF-8 bytes. Then CRLF, then "c".
    private const string Text = "a\U0001F600b\r\nc";

    [TestMethod]
    public void ToOffset_CharacterPastLineEndUtf16_ClampsToContentEnd()
    {
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(0, 99), PositionEncoding.Utf16);

        Assert.AreEqual(4, result.Value);
    }

    [TestMethod]
    public void ToOffset_CharacterPastLineEndUtf32_ClampsToContentEnd()
    {
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(0, 9), PositionEncoding.Utf32);

        Assert.AreEqual(4, result.Value);
    }

    [TestMethod]
    public void ToOffset_CharacterPastLineEndUtf8_ClampsToContentEnd()
    {
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(0, 99), PositionEncoding.Utf8);

        Assert.AreEqual(4, result.Value);
    }

    [TestMethod]
    public void ToOffset_SurrogatePairCharacterUtf8_MapsAfterFourByteCodePoint()
    {
        // Character 5 in UTF-8 is the 'b', which sits after the 4-byte emoji.
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(0, 5), PositionEncoding.Utf8);

        Assert.AreEqual(3, result.Value);
    }

    [TestMethod]
    public void ToOffset_CrLfLineClampsBeforeLineBreak_DoesNotLandOnCarriageReturn()
    {
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(0, 50), PositionEncoding.Utf16);

        Assert.AreEqual(4, result.Value);
        Assert.AreNotEqual(5, result.Value);
    }

    [TestMethod]
    public void ToOffset_LastLineClampsToDocumentEnd_ReturnsLength()
    {
        var snapshot = ResultTestJson.Snapshot(Text);

        var result = LspPositionConversion.ToOffset(snapshot, new LspPosition(1, 40), PositionEncoding.Utf16);

        Assert.AreEqual(snapshot.Length, result.Value);
    }

    [TestMethod]
    public void ToOffset_LineBeyondDocument_Fails()
    {
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(2, 0), PositionEncoding.Utf16);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void ToOffset_CharacterInsideSurrogatePairUtf16_Fails()
    {
        // UTF-16 character 2 is the low surrogate of the emoji, which is not a code point boundary.
        var result = LspPositionConversion.ToOffset(ResultTestJson.Snapshot(Text), new LspPosition(0, 2), PositionEncoding.Utf16);

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public void ToTextRange_ReversedBounds_Fails()
    {
        var range = new LspRange(new LspPosition(0, 3), new LspPosition(0, 1));

        var result = LspPositionConversion.ToTextRange(ResultTestJson.Snapshot(Text), range, PositionEncoding.Utf16);

        Assert.IsFalse(result.IsSuccess);
    }

    [TestMethod]
    public void FromOffset_OffsetAfterEmoji_ReturnsEncodingColumn()
    {
        var result = LspPositionConversion.FromOffset(ResultTestJson.Snapshot(Text), 3, PositionEncoding.Utf16);

        Assert.AreEqual(new LspPosition(0, 3), result.Value);
    }
}
