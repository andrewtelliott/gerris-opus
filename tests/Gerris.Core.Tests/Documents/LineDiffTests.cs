using Gerris.Core.Documents;
using Gerris.Core.Results;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-253: the line diff returns exactly the changed lines, with 1-based numbers, and bounds its work.</summary>
[TestClass]
public sealed class LineDiffTests
{
    [TestMethod]
    public void Compare_IdenticalTexts_ReturnsNoChanges()
    {
        var result = LineDiff.Compare("a\nb\n", "a\nb\n");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(0, result.Value.Count);
    }

    [TestMethod]
    public void Compare_ReplacedMiddleLine_ReturnsRemovedOldAndAddedNew()
    {
        var result = LineDiff.Compare("one\ntwo\nthree\n", "one\n2\nthree\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(
            new[] { new DiffLine(DiffKind.Removed, 2, "two"), new DiffLine(DiffKind.Added, 2, "2") },
            result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_AppendedLine_ReturnsAddedAtItsNewLineNumber()
    {
        var result = LineDiff.Compare("a\n", "a\nb\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(new[] { new DiffLine(DiffKind.Added, 2, "b") }, result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_TextWithoutTrailingNewline_DoesNotInventEmptyLine()
    {
        var result = LineDiff.Compare("a\nb", "a\nb\n");

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(0, result.Value.Count);
    }

    [TestMethod]
    public void Compare_EmptyOldText_ReturnsEveryNewLineAsAdded()
    {
        var result = LineDiff.Compare(string.Empty, "x\ny\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(
            new[] { new DiffLine(DiffKind.Added, 1, "x"), new DiffLine(DiffKind.Added, 2, "y") },
            result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_ChangesScatteredAcrossText_ReturnsThemInDocumentOrder()
    {
        var result = LineDiff.Compare("a\nb\nc\nd\n", "A\nb\nc\nD\n");

        Assert.IsTrue(result.IsSuccess);
        CollectionAssert.AreEqual(
            new[]
            {
                new DiffLine(DiffKind.Removed, 1, "a"),
                new DiffLine(DiffKind.Added, 1, "A"),
                new DiffLine(DiffKind.Removed, 4, "d"),
                new DiffLine(DiffKind.Added, 4, "D"),
            },
            result.Value.ToArray());
    }

    [TestMethod]
    public void Compare_TooManyEdits_ReturnsLimitExceeded()
    {
        var before = string.Join('\n', Enumerable.Range(0, LineDiff.MaxEdits + 10).Select(i => $"old{i}"));
        var after = string.Join('\n', Enumerable.Range(0, LineDiff.MaxEdits + 10).Select(i => $"new{i}"));

        var result = LineDiff.Compare(before, after);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
    }

    [TestMethod]
    public void Compare_TextsOverCharacterLimit_ReturnsLimitExceededWithoutDiffing()
    {
        var big = new string('x', LineDiff.MaxChars / 2 + 1);

        var result = LineDiff.Compare(big, big);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.LimitExceeded, result.Error!.Code);
    }
}
