using Gerris.Core.Documents;
using Gerris.Core.Text;

namespace Gerris.Core.Tests.Text;

/// <summary>G-018: immutable ranges reject invalid bounds; versions only move forward.</summary>
[TestClass]
public sealed class TextRangeAndVersionTests
{
    [TestMethod]
    [DataRow(-1, 0)]
    [DataRow(5, 4)]
    [DataRow(-3, -1)]
    public void FromBounds_InvalidBounds_AreRejected(int start, int end)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextRange.FromBounds(start, end));
        Assert.IsFalse(TextRange.TryFromBounds(start, end, out _));
    }

    [TestMethod]
    [DataRow(0, -1)]
    [DataRow(int.MaxValue, 1)]
    public void FromStartLength_NegativeOrOverflowingLength_IsRejected(int start, int length)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => TextRange.FromStartLength(start, length));
    }

    [TestMethod]
    public void FromBounds_ValidBounds_ExposeImmutableHalfOpenRange()
    {
        var range = TextRange.FromBounds(3, 7);
        var caret = TextRange.Caret(5);

        Assert.AreEqual((3, 7, 4, false), (range.Start, range.End, range.Length, range.IsEmpty));
        Assert.IsTrue(caret.IsEmpty);
        Assert.IsTrue(range.Contains(3));
        Assert.IsFalse(range.Contains(7));
        Assert.AreEqual(range, TextRange.FromStartLength(3, 4));
    }

    [TestMethod]
    public void FitsIn_RangePastDocumentEnd_IsNotValidForThatDocument()
    {
        Assert.IsTrue(TextRange.FromBounds(0, 10).FitsIn(10));
        Assert.IsFalse(TextRange.FromBounds(5, 11).FitsIn(10));
        Assert.IsTrue(TextRange.Caret(10).FitsIn(10));
        Assert.IsFalse(TextRange.Caret(11).FitsIn(10));
    }

    [TestMethod]
    public void Overlaps_SharedCodeUnitsOnly_TouchingRangesDoNotOverlap()
    {
        var a = TextRange.FromBounds(2, 5);

        Assert.IsTrue(a.Overlaps(TextRange.FromBounds(4, 8)));
        Assert.IsFalse(a.Overlaps(TextRange.FromBounds(5, 8)));
        Assert.IsFalse(a.Overlaps(TextRange.Caret(5)));
        Assert.IsTrue(a.Overlaps(TextRange.FromBounds(0, 10)));
    }

    [TestMethod]
    public void Next_RepeatedFromInitial_IncreasesStrictlyMonotonically()
    {
        var version = DocumentVersion.Initial;
        for (var i = 0; i < 10_000; i++)
        {
            var next = version.Next();
            Assert.IsTrue(next > version);
            Assert.AreEqual(version.Value + 1, next.Value);
            version = next;
        }

        Assert.AreEqual(10_001, version.Value);
    }

    [TestMethod]
    public void Next_AtMaximum_ThrowsInsteadOfWrappingAround()
    {
        var last = DocumentVersion.FromValue(long.MaxValue);

        Assert.ThrowsExactly<OverflowException>(() => last.Next());
    }

    [TestMethod]
    [DataRow(0L)]
    [DataRow(-5L)]
    public void FromValue_BelowInitial_IsRejected(long value)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => DocumentVersion.FromValue(value));
    }
}
