using System.Text.Json;
using Gerris.Core.Paths;
using Gerris.Core.Text;
using Gerris.Engine;
using Gerris.Core.Documents;
using Gerris.Languages.Lsp;
using Gerris.TestKit;
using Microsoft.Extensions.Time.Testing;

namespace Gerris.Architecture.Tests;

/// <summary>
/// G-289: an idle language server is shut down through the engine after <c>languageServer.idleTimeoutMinutes</c>, while
/// its document keeps the unsaved text, and the next completion starts a server again.
/// </summary>
[TestClass]
public sealed class LanguageIdleEngineTests
{
    [TestMethod]
    public async Task IdleSweep_UnsavedEditPastDeadline_ShutsServerDownAndKeepsDocumentText()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        WriteUserLanguage(temp);
        temp.WriteText("data/settings.json", """{ "languageServer": { "idleTimeoutMinutes": 1 } }""");
        var clock = new FakeTimeProvider();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data"), Time: clock));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var document = workspace.Documents.Open("a.demo").Value.Document;
        var path = AbsolutePath.FromOs(temp.PathOf("proj/a.demo"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        Assert.IsTrue((await LanguageFeatures.CompleteAsync(session, document, path, 3, timeout.Token)).IsSuccess);
        Assert.IsTrue(session.IsRunning);
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "q")]).IsSuccess);

        await SweepUntilStoppedAsync(engine, session, clock, timeout.Token);

        Assert.IsFalse(session.IsRunning);
        Assert.AreEqual("qlet x", document.Snapshot.GetText());
    }

    [TestMethod]
    public async Task Complete_AfterIdleShutdown_StartsServerAgainWithUnsavedDocument()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        WriteUserLanguage(temp);
        temp.WriteText("data/settings.json", """{ "languageServer": { "idleTimeoutMinutes": 1 } }""");
        var clock = new FakeTimeProvider();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: temp.PathOf("data"), Time: clock));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var document = workspace.Documents.Open("a.demo").Value.Document;
        var path = AbsolutePath.FromOs(temp.PathOf("proj/a.demo"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        Assert.IsTrue((await LanguageFeatures.CompleteAsync(session, document, path, 3, timeout.Token)).IsSuccess);
        Assert.IsTrue(document.ApplyEdits(document.Version, [new TextEdit(TextRange.FromBounds(0, 0), "q")]).IsSuccess);
        await SweepUntilStoppedAsync(engine, session, clock, timeout.Token);
        Assert.IsFalse(session.IsRunning);

        var completion = await LanguageFeatures.CompleteAsync(session, document, path, 4, timeout.Token);

        Assert.IsTrue(completion.IsSuccess, completion.Error?.Message);
        Assert.IsTrue(session.IsRunning);
        Assert.AreEqual("qlet x", document.Snapshot.GetText());
    }

    /// <summary>
    /// Lets idle deadlines pass until a sweep stopped the server. A sweep skips a server that still has the edit in transit,
    /// so one deadline is not always enough.
    /// </summary>
    private static async Task SweepUntilStoppedAsync(GerrisEngine engine, LanguageServerSession session, FakeTimeProvider clock, CancellationToken cancellationToken)
    {
        while (session.IsRunning)
        {
            clock.Advance(TimeSpan.FromSeconds(90));
            await engine.LanguageSessions.LastSweep;
            await Task.Delay(10, cancellationToken);
        }
    }

    private static void WriteUserLanguage(TempWorkspace temp)
    {
        var server = $", \"languageServer\": {{ \"command\": {JsonSerializer.Serialize(FakeProcess.ExecutablePath)}, \"args\": [\"lsp:demoItem\"] }}";
        temp.WriteText("data/languages/demo.json", $"{{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"]{server} }}");
        temp.WriteText("data/languages/demo.tmLanguage.json", """{ "scopeName": "source.demo", "patterns": [] }""");
    }
}
