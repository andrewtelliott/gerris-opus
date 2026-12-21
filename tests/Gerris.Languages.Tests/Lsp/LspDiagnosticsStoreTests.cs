using Gerris.Languages.Lsp;
using Gerris.Languages.Lsp.Results;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Gerris.Languages.Tests.Lsp;

[TestClass]
public sealed class LspDiagnosticsStoreTests
{
    private static readonly LspDocumentUri Document = new(new Uri("file:///work/a.txt"), null);

    [TestMethod]
    public void Publish_NewSet_ReplacesPreviousSet()
    {
        var store = new LspDiagnosticsStore();
        store.Publish(Publish(1, Diagnostic("old")), currentVersion: 1);

        store.Publish(Publish(1, Diagnostic("new")), currentVersion: 1);

        Assert.AreEqual("new", Only(store).Message);
    }

    [TestMethod]
    public void Publish_ExactDuplicatesInOneSet_KeepsOne()
    {
        var store = new LspDiagnosticsStore();

        store.Publish(Publish(null, Diagnostic("same"), Diagnostic("same")), currentVersion: null);

        Assert.AreEqual("same", Only(store).Message);
    }

    [TestMethod]
    public void Publish_OlderVersion_IsRejectedAndKeepsCurrentSet()
    {
        var store = new LspDiagnosticsStore();
        store.Publish(Publish(5, Diagnostic("current")), currentVersion: 5);

        var accepted = store.Publish(Publish(3, Diagnostic("stale")), currentVersion: 5);

        Assert.IsFalse(accepted);
        Assert.AreEqual("current", Only(store).Message);
    }

    [TestMethod]
    public void Publish_UnversionedOrDocumentNotOpen_IsAccepted()
    {
        var store = new LspDiagnosticsStore();

        Assert.IsTrue(store.Publish(Publish(null, Diagnostic("unversioned")), currentVersion: 5));
        Assert.IsTrue(store.Publish(Publish(1, Diagnostic("not open")), currentVersion: null));

        Assert.AreEqual("not open", Only(store).Message);
    }

    [TestMethod]
    public void Clear_AfterPublish_ForReturnsEmpty()
    {
        var store = new LspDiagnosticsStore();
        store.Publish(Publish(1, Diagnostic("gone")), currentVersion: 1);

        store.Clear(Document);

        Assert.AreEqual(0, store.For(Document).Count);
    }

    [TestMethod]
    public void Publish_AfterClear_StoresTheNewSet()
    {
        var store = new LspDiagnosticsStore();
        store.Publish(Publish(1, Diagnostic("before close")), currentVersion: 1);
        store.Clear(Document);

        store.Publish(Publish(1, Diagnostic("after reopen")), currentVersion: 1);

        Assert.AreEqual("after reopen", Only(store).Message);
    }

    private static PublishDiagnosticsResult Publish(int? version, params LspDiagnostic[] diagnostics) =>
        new(Document, version, diagnostics, DroppedItems: 0);

    private static LspDiagnostic Diagnostic(string message) =>
        new(new LspRange(new LspPosition(0, 0), new LspPosition(0, 1)), 1, null, null, message, []);

    private static LspDiagnostic Only(LspDiagnosticsStore store)
    {
        var set = store.For(Document);
        Assert.AreEqual(1, set.Count);
        return set[0];
    }
}
