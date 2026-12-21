using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Providers;
using Gerris.Languages.Syntax;
using Gerris.TestKit;

namespace Gerris.Languages.Tests.Highlighting;

/// <summary>
/// G-322: a user's language definition and a TextMate grammar sitting next to it are honoured without rebuilding,
/// and a grammar from an untrusted workspace is never loaded.
/// </summary>
[TestClass]
public sealed class UserGrammarTests
{
    private const string DemoDefinition = """{ "id": "demo", "name": "Demo", "extensions": [".demo"] }""";

    private const string DemoGrammar =
        """{ "scopeName": "source.demo", "patterns": [ { "name": "keyword.control.demo", "match": "\\blet\\b" }, { "name": "string.quoted.demo", "match": "\"[^\"]*\"" } ] }""";

    [TestMethod]
    public void TokenizeLine_UserDefinitionWithItsGrammar_ColorsTheKeywordAndTheString()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("data/languages/demo.json", DemoDefinition);
        workspace.WriteText("data/languages/demo.tmLanguage.json", DemoGrammar);

        var registry = LanguageRegistry.Load(LanguageRegistry.UserDirectoryIn(workspace.PathOf("data")));
        var highlighter = new FallbackHighlighter(new GrammarStore());
        var selection = highlighter.Select(registry.Detect("notes.demo"));

        Assert.AreEqual(HighlightEngine.TextMate, selection.Engine, selection.Reason?.ToString());
        var spans = new List<HighlightSpan>();
        highlighter.TokenizeLine(selection, "let name = \"gerris\"".AsMemory(), null, spans, out var complete);

        Assert.IsTrue(complete);
        Assert.Contains(new HighlightSpan(0, 3, HighlightCategory.Keyword), spans);
        Assert.Contains(new HighlightSpan(11, 8, HighlightCategory.String), spans);
    }

    [TestMethod]
    public void Select_GrammarFromWorkspaceDefinition_StaysPlainWithWorkspaceUntrustedReason()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("ws/demo.json", DemoDefinition);
        workspace.WriteText("ws/demo.tmLanguage.json", DemoGrammar);

        var registry = LanguageRegistry.Load(new DefinitionDirectory(workspace.PathOf("ws"), DefinitionOrigin.Workspace));
        var selection = new FallbackHighlighter(new GrammarStore()).Select(registry.Detect("notes.demo"));

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.IsNotNull(selection.Reason);
        Assert.AreEqual(ErrorCodes.PermissionDenied, selection.Reason.Code);
        Assert.AreEqual(ProviderExecutableResolver.WorkspaceUntrusted, selection.Reason.Details!["reason"]);
    }

    [TestMethod]
    public void Select_UserGrammarThatIsNotJson_ReportsTheFallbackWithoutThrowing()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("data/languages/demo.json", DemoDefinition);
        workspace.WriteText("data/languages/demo.tmLanguage.json", "{ not json");

        var registry = LanguageRegistry.Load(LanguageRegistry.UserDirectoryIn(workspace.PathOf("data")));
        var selection = new FallbackHighlighter(new GrammarStore()).Select(registry.Detect("notes.demo"));

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.IsNotNull(selection.Reason);
        Assert.AreEqual(FallbackHighlighter.TextMateUnavailable, selection.Reason.Details!["reason"]);
    }

    [TestMethod]
    public void Select_GrammarFromWorkspaceDefinitionInTrustedWorkspace_HighlightsWithTheGrammar()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("ws/demo.json", DemoDefinition);
        workspace.WriteText("ws/demo.tmLanguage.json", DemoGrammar);
        var root = WorkspaceRoot.Open(workspace.PathOf("ws")).Value!;

        var registry = LanguageRegistry.Load(new DefinitionDirectory(workspace.PathOf("ws"), DefinitionOrigin.Workspace));
        var selection = new FallbackHighlighter(new GrammarStore()).Select(registry.Detect("notes.demo"), new ProviderWorkspace(root, IsTrusted: true));

        Assert.AreEqual(HighlightEngine.TextMate, selection.Engine, selection.Reason?.ToString());
    }

    [TestMethod]
    public void Select_WorkspaceDefinitionInUntrustedWorkspace_StaysPlainEvenWithAnExplicitUntrustedWorkspace()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("ws/demo.json", DemoDefinition);
        workspace.WriteText("ws/demo.tmLanguage.json", DemoGrammar);
        var root = WorkspaceRoot.Open(workspace.PathOf("ws")).Value!;

        var registry = LanguageRegistry.Load(new DefinitionDirectory(workspace.PathOf("ws"), DefinitionOrigin.Workspace));
        var selection = new FallbackHighlighter(new GrammarStore()).Select(registry.Detect("notes.demo"), new ProviderWorkspace(root, IsTrusted: false));

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
        Assert.AreEqual(ProviderExecutableResolver.WorkspaceUntrusted, selection.Reason!.Details!["reason"]);
    }

    [TestMethod]
    public void Select_DefinitionWithoutGrammarAfterOneWithGrammar_StaysPlain()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("data/languages/demo.json", DemoDefinition);
        workspace.WriteText("data/languages/demo.tmLanguage.json", DemoGrammar);
        workspace.WriteText("bare/languages/demo.json", DemoDefinition);
        var highlighter = new FallbackHighlighter(new GrammarStore());
        var withGrammar = LanguageRegistry.Load(LanguageRegistry.UserDirectoryIn(workspace.PathOf("data")));
        Assert.AreEqual(HighlightEngine.TextMate, highlighter.Select(withGrammar.Detect("notes.demo")).Engine);

        var withoutGrammar = LanguageRegistry.Load(LanguageRegistry.UserDirectoryIn(workspace.PathOf("bare")));
        var selection = highlighter.Select(withoutGrammar.Detect("notes.demo"));

        Assert.AreEqual(HighlightEngine.Plain, selection.Engine);
    }
}
