using Gerris.Core.Results;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-207: commandLineArgs is split with the documented rules (quotes, escaped quotes, backslashes, spaces).</summary>
[TestClass]
public sealed class CommandLineArgumentsTests
{
    [TestMethod]
    public void Split_SpacesAndTabsRunsOfSeparators_SeparatesArguments()
    {
        CollectionAssert.AreEqual(new[] { "a", "b", "c" }, Split("  a \t b   c "));
    }

    [TestMethod]
    public void Split_QuotedSection_KeepsSpacesInOneArgument()
    {
        CollectionAssert.AreEqual(new[] { "hello world", "x" }, Split("\"hello world\" x"));
    }

    [TestMethod]
    public void Split_EscapedQuote_IsLiteralQuote()
    {
        CollectionAssert.AreEqual(new[] { "say", "\"hi\"" }, Split("say \\\"hi\\\""));
    }

    [TestMethod]
    public void Split_BackslashesBeforeClosingQuote_HalveAndCloseQuote()
    {
        // "C:\dir\\" x  ->  C:\dir\  and  x
        CollectionAssert.AreEqual(new[] { "C:\\dir\\", "x" }, Split("\"C:\\dir\\\\\" x"));
    }

    [TestMethod]
    public void Split_OddBackslashesBeforeQuote_GiveLiteralQuoteAfterHalvedBackslashes()
    {
        // a\\\"b  ->  a\"b
        CollectionAssert.AreEqual(new[] { "a\\\"b" }, Split("a\\\\\\\"b"));
    }

    [TestMethod]
    public void Split_EmptyQuotes_ProducesEmptyArgument()
    {
        CollectionAssert.AreEqual(new[] { "a", string.Empty, "b" }, Split("a \"\" b"));
    }

    [TestMethod]
    public void Split_UnterminatedQuote_ReturnsInvalidArgument()
    {
        var result = CommandLineArguments.Split("\"open value");

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
    }

    [TestMethod]
    public void Split_EmptyOrWhitespaceOnly_ReturnsNoArguments()
    {
        Assert.AreEqual(0, Split("   ").Length);
    }

    private static string[] Split(string commandLine)
    {
        var result = CommandLineArguments.Split(commandLine);
        Assert.IsTrue(result.IsSuccess, result.Error?.Message);
        return result.Value.ToArray();
    }
}
