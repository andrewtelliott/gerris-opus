using Gerris.Core.Documents;
using Gerris.Desktop.Recovery;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>G-321: an interrupted session's unsaved text is offered when its workspace opens; nothing changes without the user's choice.</summary>
[TestClass]
public sealed class RecoveryPromptTests
{
    private const string Edited = "unsaved on disk";

    [TestMethod]
    public void OfferRecovery_Restore_OpensTheFileOnceAsADirtyTab()
    {
        using var temp = TempWorkspace.Create();
        var data = temp.PathOf("data");
        Interrupt(temp, data);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp, data);
            var dialogs = new FakeShellDialogs();
            dialogs.RecoveryAnswers.Enqueue(RecoveryDecision.Restore);
            var window = new ShellWindow(engine, dialogs);

            await window.OfferRecoveryAsync();

            Assert.AreEqual("recovery:a.txt", dialogs.Asked.Single());
            var open = engine.Workspaces.Current!.Documents.OpenDocuments.Single();
            Assert.IsTrue(open.Document.IsDirty);
            Assert.AreEqual(Edited, open.Document.Current.Snapshot.GetText());
            Assert.AreSame(open, window.Tabs.Active!.Open);
            Assert.AreEqual(1, window.Tabs.Tabs.Count);
            Assert.AreEqual("on disk", File.ReadAllText(temp.PathOf("proj/a.txt")));
        });
    }

    [TestMethod]
    public void OfferRecovery_Discard_DeletesTheEntryAndOpensNothing()
    {
        using var temp = TempWorkspace.Create();
        var data = temp.PathOf("data");
        Interrupt(temp, data);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp, data);
            var dialogs = new FakeShellDialogs();
            dialogs.RecoveryAnswers.Enqueue(RecoveryDecision.Discard);

            await new ShellWindow(engine, dialogs).OfferRecoveryAsync();

            Assert.IsEmpty(engine.Workspaces.Current!.Documents.OpenDocuments);
            Assert.IsEmpty(engine.Recovery!.Recoverable);
            Assert.AreEqual("on disk", File.ReadAllText(temp.PathOf("proj/a.txt")));
        });
    }

    [TestMethod]
    public void OfferRecovery_Later_KeepsTheEntryAndChangesNothing()
    {
        using var temp = TempWorkspace.Create();
        var data = temp.PathOf("data");
        Interrupt(temp, data);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp, data);
            var dialogs = new FakeShellDialogs();
            dialogs.RecoveryAnswers.Enqueue(RecoveryDecision.Later);

            await new ShellWindow(engine, dialogs).OfferRecoveryAsync();

            Assert.AreEqual(1, dialogs.Asked.Count);
            Assert.IsEmpty(engine.Workspaces.Current!.Documents.OpenDocuments);
            Assert.AreEqual(1, engine.Recovery!.Recoverable.Count);
        });
    }

    [TestMethod]
    public void OfferRecovery_FileChangedOnDisk_IsMarkedWhenRestored()
    {
        using var temp = TempWorkspace.Create();
        var data = temp.PathOf("data");
        Interrupt(temp, data);
        temp.WriteText("proj/a.txt", "changed elsewhere");
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp, data);
            var dialogs = new FakeShellDialogs();
            dialogs.RecoveryAnswers.Enqueue(RecoveryDecision.Restore);

            await new ShellWindow(engine, dialogs).OfferRecoveryAsync();

            Assert.IsTrue(dialogs.Asked.Any(asked => asked.StartsWith("error:Changed on disk since their unsaved text was captured: a.txt", StringComparison.Ordinal)));
            var open = engine.Workspaces.Current!.Documents.OpenDocuments.Single();
            Assert.IsTrue(open.Document.IsDirty);
            Assert.AreEqual(Edited, open.Document.Current.Snapshot.GetText());
        });
    }

    [TestMethod]
    public void OfferRecovery_WorkspaceOpenedAfterTheWindowIsShown_IsOfferedAgain()
    {
        using var temp = TempWorkspace.Create();
        var data = temp.PathOf("data");
        Interrupt(temp, data);
        UiSession.Run(() =>
        {
            using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: data));
            var dialogs = new FakeShellDialogs();
            dialogs.RecoveryAnswers.Enqueue(RecoveryDecision.Later);
            var window = new ShellWindow(engine, dialogs);
            window.Show();
            Assert.IsEmpty(dialogs.Asked, "No workspace is open yet.");

            Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).IsSuccess);

            Assert.AreEqual("recovery:a.txt", dialogs.Asked.Single());
            Assert.HasCount(1, engine.Recovery!.Recoverable);
            window.Close();
        });
    }

    /// <summary>Leaves an interrupted session's journal behind: the journal is released without ending its session, as a crash would.</summary>
    private static void Interrupt(TempWorkspace temp, string data)
    {
        temp.WriteText("proj/a.txt", "on disk");
        var engine = Create(temp, data);
        Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).IsSuccess);
        var document = engine.Workspaces.Current!.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);
        engine.Recovery!.Flush();
        engine.Recovery.Dispose();
    }

    /// <summary>A desktop engine whose workspace (<c>proj</c>) is open; the caller disposes it.</summary>
    private static GerrisEngine Create(TempWorkspace temp, string data)
    {
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: data));
        Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).IsSuccess);
        return engine;
    }
}
