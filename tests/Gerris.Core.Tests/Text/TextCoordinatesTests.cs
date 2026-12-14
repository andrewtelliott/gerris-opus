using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Text;

/// <summary>G-032: UTF-16, UTF-8 and scalar position round trips and rejection of interior positions.</summary>
[TestClass]
public sealed class TextCoordinatesTests
{
    // Line 0: a 😀 b (surrogate pair) · line 1: e + combining acute, x · line 2: CJK + ASCII · line 3: after CRLF
    private const string Text = "a😀b\ne\u0301x\n水黽ok\r\nend👩‍💻";

    private static readonly TextSnapshot Snapshot = TextBuffer.FromText(Text).Snapshot;

    [TestMethod]
    [DataRow(PositionEncoding.Utf16)]
    [DataRow(PositionEncoding.Utf8)]
    [DataRow(PositionEncoding.Utf32)]
    public void ToPositionThenToOffset_EveryValidBoundary_RoundTrips(PositionEncoding encoding)
    {
        var checkedOffsets = 0;
        for (var offset = 0; offset <= Text.Length; offset++)
        {
            var insidePair = offset > 0 && offset < Text.Length && char.IsLowSurrogate(Text[offset]) && char.IsHighSurrogate(Text[offset - 1]);
            var insideCrlf = offset > 0 && offset < Text.Length && Text[offset - 1] == '\r' && Text[offset] == '\n';
            var position = TextCoordinates.ToPosition(Snapshot, offset, encoding);
            if (insidePair || insideCrlf)
            {
                Assert.IsFalse(position.IsSuccess, $"offset {offset} should be rejected");
                continue;
            }

            Assert.IsTrue(position.IsSuccess, position.Error?.ToString());
            Assert.AreEqual(offset, TextCoordinates.ToOffset(Snapshot, position.Value, encoding).Value, $"{encoding} offset {offset}");
            checkedOffsets++;
        }

        Assert.AreEqual(20, checkedOffsets, "24 offsets minus 3 surrogate-pair interiors minus 1 CRLF interior.");
    }

    [TestMethod]
    [DataRow(PositionEncoding.Utf16, 3)]
    [DataRow(PositionEncoding.Utf8, 5)]
    [DataRow(PositionEncoding.Utf32, 2)]
    public void ToPosition_AfterEmoji_CountsUnitsOfEncoding(PositionEncoding encoding, int character)
    {
        var offsetOfB = Text.IndexOf('b', StringComparison.Ordinal);

        Assert.AreEqual(new LinePosition(0, character), TextCoordinates.ToPosition(Snapshot, offsetOfB, encoding).Value);
    }

    [TestMethod]
    [DataRow(PositionEncoding.Utf16, 2)]
    [DataRow(PositionEncoding.Utf8, 6)]
    [DataRow(PositionEncoding.Utf32, 2)]
    public void ToPosition_AfterCjk_CountsThreeUtf8BytesPerCharacter(PositionEncoding encoding, int character)
    {
        var offsetOfO = Text.IndexOf("ok", StringComparison.Ordinal);

        Assert.AreEqual(new LinePosition(2, character), TextCoordinates.ToPosition(Snapshot, offsetOfO, encoding).Value);
    }

    [TestMethod]
    public void ToPosition_BetweenBaseAndCombiningMark_IsAValidCodePointBoundary()
    {
        var offset = Text.IndexOf('\u0301', StringComparison.Ordinal);

        Assert.AreEqual(new LinePosition(1, 1), TextCoordinates.ToPosition(Snapshot, offset, PositionEncoding.Utf32).Value);
        Assert.AreEqual(new LinePosition(1, 1), TextCoordinates.ToPosition(Snapshot, offset, PositionEncoding.Utf8).Value);
    }

    [TestMethod]
    [DataRow(0, 2, PositionEncoding.Utf16)]
    [DataRow(0, 2, PositionEncoding.Utf8)]
    [DataRow(0, 4, PositionEncoding.Utf8)]
    [DataRow(2, 1, PositionEncoding.Utf8)]
    [DataRow(0, 5, PositionEncoding.Utf16)]
    [DataRow(1, 4, PositionEncoding.Utf32)]
    [DataRow(4, 0, PositionEncoding.Utf16)]
    [DataRow(-1, 0, PositionEncoding.Utf16)]
    [DataRow(0, -1, PositionEncoding.Utf8)]
    public void ToOffset_InteriorOrOutOfRangePositions_AreRejected(int line, int character, PositionEncoding encoding)
    {
        var result = TextCoordinates.ToOffset(Snapshot, new LinePosition(line, character), encoding);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void ToPosition_InsideSurrogatePairOrCrlfOrPastEnd_IsRejected()
    {
        Assert.IsFalse(TextCoordinates.ToPosition(Snapshot, 2, PositionEncoding.Utf16).IsSuccess, "between the halves of 😀");
        Assert.IsFalse(TextCoordinates.ToPosition(Snapshot, Text.IndexOf("\r\n", StringComparison.Ordinal) + 1, PositionEncoding.Utf8).IsSuccess);
        Assert.IsFalse(TextCoordinates.ToPosition(Snapshot, Text.Length + 1, PositionEncoding.Utf16).IsSuccess);
    }

    [TestMethod]
    public void ToOffset_EndOfLineContent_IsValidAndPrecedesTerminator()
    {
        var crlf = Text.IndexOf("\r\n", StringComparison.Ordinal);

        Assert.AreEqual(crlf, TextCoordinates.ToOffset(Snapshot, new LinePosition(2, 4), PositionEncoding.Utf16).Value);
        Assert.AreEqual(Text.Length, TextCoordinates.ToOffset(Snapshot, new LinePosition(3, 8), PositionEncoding.Utf16).Value);
        Assert.AreEqual(Text.Length, TextCoordinates.ToOffset(Snapshot, new LinePosition(3, 3 + 11), PositionEncoding.Utf8).Value, "👩‍💻 is 11 UTF-8 bytes (ZWJ sequence)");
    }
}
