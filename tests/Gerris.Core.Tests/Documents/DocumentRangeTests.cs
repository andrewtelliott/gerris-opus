using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-250: ranges are read by UTF-16 offset, bounded, and never split a surrogate pair.</summary>
[TestClass]
public sealed class DocumentRangeTests
{
    [TestMethod]
    public void Read_ValidRange_ReturnsThatText()
    {
        var text = TextBuffer.FromText("hello world").Snapshot;

        var result = DocumentRange.Read(text, 6, 5);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("world", result.Value);
    }

    [TestMethod]
    public void Read_RangeEndingPastDocument_ReturnsInvalidArgument()
    {
        var text = TextBuffer.FromText("abc").Snapshot;

        var result = DocumentRange.Read(text, 2, 5);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Read_LengthAboveMaximum_ReturnsInvalidArgument()
    {
        var text = TextBuffer.FromText(new string('a', DocumentRange.MaxLength + 1)).Snapshot;

        var result = DocumentRange.Read(text, 0, DocumentRange.MaxLength + 1);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Read_NegativeOffset_ReturnsInvalidArgument()
    {
        var text = TextBuffer.FromText("abc").Snapshot;

        var result = DocumentRange.Read(text, -1, 1);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Read_StartInsideSurrogatePair_ReturnsInvalidArgument()
    {
        var text = TextBuffer.FromText("a\U0001F600b").Snapshot;

        var result = DocumentRange.Read(text, 2, 1);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Read_EndInsideSurrogatePair_ReturnsInvalidArgument()
    {
        var text = TextBuffer.FromText("a\U0001F600b").Snapshot;

        var result = DocumentRange.Read(text, 0, 2);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Read_RangeCoveringWholePair_ReturnsIt()
    {
        var text = TextBuffer.FromText("a\U0001F600b").Snapshot;

        var result = DocumentRange.Read(text, 1, 2);

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual("\U0001F600", result.Value);
    }
}
