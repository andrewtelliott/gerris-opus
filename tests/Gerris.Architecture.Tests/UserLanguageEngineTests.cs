using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.Languages.Definitions;
using Gerris.Languages.Highlighting;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// G-322: a user language defined in the engine's data directory is honoured without rebuilding: it is detected,
/// highlighted with its grammar, and its language server answers completion for an opened document.
/// </summary>
[TestClass]
public sealed class UserLanguageEngineTests
{
    private const string Grammar =
        """{ "scopeName": "source.demo", "patterns": [ { "name": "keyword.control.demo", "match": "\\blet\\b" } ] }""";

    [TestMethod]
    public void Languages_UserDefinitionInDataDirectory_DetectsTheUserLanguage()
    {
        using var temp = TempWorkspace.Create();
        WriteUserLanguage(temp, serverOperation: null);
        using var engine = HeadlessHost.CreateEngine(temp.PathOf("data"));

        var language = engine.Languages.Detect("notes.demo");

        Assert.AreEqual("demo", language.Id);
        Assert.AreEqual(DefinitionOrigin.User, language.Origin);
    }

    [TestMethod]
    public void Highlight_OpenedDemoDocument_ColorsTheKeywordWithTheUserGrammar()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        WriteUserLanguage(temp, serverOperation: null);
        using var engine = HeadlessHost.CreateEngine(temp.PathOf("data"));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(workspace.Documents.Open("a.demo").IsSuccess);
        var highlighter = new FallbackHighlighter(engine.Syntax.Grammars);

        var selection = highlighter.Select(
            engine.Languages.Detect("a.demo"),
            new ProviderWorkspace(workspace.Root, engine.IsTrusted(workspace.Root)));
        var spans = new List<HighlightSpan>();
        highlighter.TokenizeLine(selection, "let x".AsMemory(), null, spans, out _);

        Assert.AreEqual(HighlightEngine.TextMate, selection.Engine, selection.Reason?.ToString());
        Assert.Contains(new HighlightSpan(0, 3, HighlightCategory.Keyword), spans);
    }

    [TestMethod]
    public async Task Complete_OpenedDemoDocumentWithUserServer_ReturnsTheServerItem()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        WriteUserLanguage(temp, serverOperation: "lsp:demoItem");
        using var engine = HeadlessHost.CreateEngine(temp.PathOf("data"));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var document = workspace.Documents.Open("a.demo").Value.Document;
        var path = AbsolutePath.FromOs(temp.PathOf("proj/a.demo"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        var completion = await LanguageFeatures.CompleteAsync(session, document, path, 3, timeout.Token);

        Assert.IsTrue(completion.IsSuccess, completion.Error?.Message);
        CollectionAssert.Contains(completion.Value.Entries.Select(entry => entry.Label).ToList(), "demoItem");
    }

    internal static void WriteUserLanguage(TempWorkspace temp, string? serverOperation)
    {
        var server = serverOperation is null
            ? string.Empty
            : $", \"languageServer\": {{ \"command\": {JsonSerializer.Serialize(FakeProcess.ExecutablePath)}, \"args\": [{JsonSerializer.Serialize(serverOperation)}] }}";
        temp.WriteText("data/languages/demo.json", $"{{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"]{server} }}");
        temp.WriteText("data/languages/demo.tmLanguage.json", Grammar);
    }
}
