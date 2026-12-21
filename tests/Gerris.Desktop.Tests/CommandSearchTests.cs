using System.Text.Json;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Desktop.Commands;

namespace Gerris.Desktop.Tests;

/// <summary>G-087: the palette's filter finds registered commands by title or category.</summary>
[TestClass]
public sealed class CommandSearchTests
{
    private static CommandRegistry Registry()
    {
        var registry = new CommandRegistry();
        Register(registry, "test.toggle-panel", "Toggle Panel", "View");
        Register(registry, "test.save-all", "Save All", "File");
        Register(registry, "test.goto", "Go to Line", "Navigate");
        return registry;
    }

    private static void Register(CommandRegistry registry, string id, string title, string category) =>
        registry.Register(new CommandDescriptor(id, title, category, ["Read"]), (_, _, _) => ValueTask.FromResult(OperationResult<JsonElement?>.Success(null)));

    [TestMethod]
    public void Find_TitleWord_FindsRegisteredCommand()
    {
        var found = CommandSearch.Find(Registry().List(), "panel");

        CollectionAssert.AreEqual(new[] { "test.toggle-panel" }, found.Select(c => c.Id).ToArray());
    }

    [TestMethod]
    public void Find_CategoryWord_FindsEveryCommandInThatCategory()
    {
        var found = CommandSearch.Find(Registry().List(), "view");

        CollectionAssert.AreEqual(new[] { "test.toggle-panel" }, found.Select(c => c.Id).ToArray());
    }

    [TestMethod]
    public void Find_MixedCase_MatchesIgnoringCase()
    {
        var found = CommandSearch.Find(Registry().List(), "SAVE all");

        CollectionAssert.AreEqual(new[] { "test.save-all" }, found.Select(c => c.Id).ToArray());
    }

    [TestMethod]
    public void Find_WordsFromDifferentCommands_MatchesNothing()
    {
        Assert.AreEqual(0, CommandSearch.Find(Registry().List(), "panel file").Count, "every word must match the same command");
    }

    [TestMethod]
    public void Find_EmptyQuery_ReturnsEveryCommandInRegistryOrder()
    {
        var found = CommandSearch.Find(Registry().List(), "   ");

        CollectionAssert.AreEqual(new[] { "test.goto", "test.save-all", "test.toggle-panel" }, found.Select(c => c.Id).ToArray());
    }
}
