using Gerris.Core.Paths;
using Gerris.Languages.Lsp;

namespace Gerris.Languages.Tests.Lsp;

/// <summary>
/// G-114: the workspace root reaches the server as a file URI that maps back to the same path, whatever characters it contains.
/// </summary>
[TestClass]
public sealed class LspFileUriTests
{
    [TestMethod]
    public void ToUri_SpaceHashPercentQuestionAndNonAscii_PercentEncodesEachSegment()
    {
        var path = AbsolutePath.FromOs("/work/space dir/a b#%?é");

        Assert.AreEqual("file:///work/space%20dir/a%20b%23%25%3F%C3%A9", LspFileUri.ToUri(path).AbsoluteUri);
    }

    [TestMethod]
    public void TryToPath_EncodedUri_DecodesBackToTheSamePath()
    {
        var path = AbsolutePath.FromOs("/work/space dir/a b#%?é");

        Assert.IsTrue(LspFileUri.TryToPath(LspFileUri.ToUri(path), out var mapped));
        Assert.AreEqual(path.Value, mapped.Value);
    }

    [TestMethod]
    public void TryToPath_NonFileUri_ReturnsFalse()
    {
        Assert.IsFalse(LspFileUri.TryToPath(new Uri("https://example.com/a"), out _));
    }
}
