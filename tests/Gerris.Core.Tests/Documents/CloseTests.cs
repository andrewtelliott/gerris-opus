using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-044: closing dirty documents follows an explicit reject/discard/save policy.</summary>
[TestClass]
public sealed class CloseTests
{
    [TestMethod]
    [DataRow(DirtyClosePolicy.Reject)]
    [DataRow(DirtyClosePolicy.Discard)]
    [DataRow(DirtyClosePolicy.Save)]
    public void Close_CleanDocument_ClosesUnderEveryPolicyWithoutWriting(DirtyClosePolicy policy)
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "clean");
        var stamp = File.GetLastWriteTimeUtc(file);
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;

        Assert.IsTrue(registry.Close(open.Id, policy).IsSuccess);

        Assert.IsNull(registry.Find("a.txt"));
        Assert.AreEqual(stamp, File.GetLastWriteTimeUtc(file));
    }

    [TestMethod]
    public void Close_DirtyWithReject_RefusesAndKeepsDocumentOpenAndDirty()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));

        var result = registry.Close(open.Id);

        Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
        Assert.AreEqual("unsaved_changes", result.Error.Details!["reason"]);
        Assert.AreSame(open, registry.Find("a.txt"));
        Assert.IsTrue(open.Document.IsDirty);
        Assert.AreEqual("base+edit", open.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Close_DirtyWithDiscard_ClosesAndDropsChanges()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));

        Assert.IsTrue(registry.Close(open.Id, DirtyClosePolicy.Discard).IsSuccess);

        Assert.IsNull(registry.Find("a.txt"));
        Assert.AreEqual("base", File.ReadAllText(workspace.PathOf("proj/a.txt")));
        Assert.AreEqual("base", registry.Open("a.txt").Value.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Close_DirtyWithSave_WritesThenCloses()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));

        Assert.IsTrue(registry.Close(open.Id, DirtyClosePolicy.Save).IsSuccess);

        Assert.IsNull(registry.Find("a.txt"));
        Assert.AreEqual("base+edit", File.ReadAllText(workspace.PathOf("proj/a.txt")));
    }

    [TestMethod]
    public void Close_DirtyWithSaveThatFails_LeavesDocumentOpenAndDirty()
    {
        using var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));
        File.WriteAllText(file, "external change");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(5));

        var result = registry.Close(open.Id, DirtyClosePolicy.Save);

        Assert.AreEqual(ErrorCodes.Conflict, result.Error!.Code);
        Assert.AreSame(open, registry.Find("a.txt"));
        Assert.IsTrue(open.Document.IsDirty);
        Assert.AreEqual("external change", File.ReadAllText(file));
    }

    [TestMethod]
    public void Close_DocumentNotOpen_ReturnsNotFound()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "x");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        registry.Close(open.Id);

        Assert.AreEqual(ErrorCodes.NotFound, registry.Close(open.Id).Error!.Code);
    }

    [TestMethod]
    public void Close_ThenUseOfRetainedDocument_EveryMutationFailsWithClosedState()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+1"));
        Edit(open.Document, TextEdit.Insert(6, "+2"));
        open.Document.Undo();
        Assert.IsTrue(registry.Save(open.Id).IsSuccess);
        var version = open.Document.Version;

        Assert.IsTrue(registry.Close(open.Id).IsSuccess);

        foreach (var result in new[]
        {
            open.Document.ApplyEdits(version, [TextEdit.Insert(0, "late")]),
            open.Document.Undo(),
            open.Document.Redo(),
            open.Document.InsertNewline(0),
            open.Document.Reload("fresh", open.Document.Format, discardChanges: true),
        })
        {
            Assert.AreEqual(ErrorCodes.InvalidState, result.Error!.Code);
            Assert.AreEqual("closed", result.Error.Details!["reason"]);
        }

        Assert.AreEqual(("base+1", version, false), (open.Document.Snapshot.GetText(), open.Document.Version, open.Document.IsDirty));
        Assert.AreEqual("base+1", registry.Open("a.txt").Value.Document.Snapshot.GetText(), "A reopen loads a fresh document.");
    }

    [TestMethod]
    [Timeout(60_000)]
    public void Close_RacingAnEdit_NeverClosesADocumentWhoseEditSucceeded()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        const int Rounds = 1_000;
        OpenDocument? open = null;
        var closed = false;
        var edited = false;
        var lost = 0;
        var refusedWhileClean = 0;
        using var start = new Barrier(2, _ => open = registry.Open("a.txt").Value);
        using var finish = new Barrier(2, _ =>
        {
            if (closed && edited)
            {
                lost++;
            }
            else if (!closed)
            {
                refusedWhileClean += open!.Document.IsDirty ? 0 : 1;
                registry.Close(open.Id, DirtyClosePolicy.Discard);
            }
        });

        var closer = new Thread(() =>
        {
            for (var round = 0; round < Rounds; round++)
            {
                start.SignalAndWait();
                closed = registry.Close(open!.Id, DirtyClosePolicy.Reject).IsSuccess;
                finish.SignalAndWait();
            }
        });
        closer.Start();
        for (var round = 0; round < Rounds; round++)
        {
            start.SignalAndWait();
            edited = open!.Document.ApplyEdits(DocumentVersion.Initial, [TextEdit.Insert(0, "x")]).IsSuccess;
            finish.SignalAndWait();
        }

        closer.Join();
        Assert.AreEqual(0, lost, "Close(Reject) reported success for a document that accepted an edit: the edit was silently dropped.");
        Assert.AreEqual(0, refusedWhileClean, "A refused close means the edit landed first.");
    }

    [TestMethod]
    public void Close_Completed_RaisesClosedOnceAfterTheDocumentLeftTheRegistry()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "base");
        var registry = Registry(workspace);
        var open = registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(4, "+edit"));
        var closed = new List<OpenDocument>();
        OpenDocument? foundByHandler = open;
        registry.Closed += document =>
        {
            closed.Add(document);
            foundByHandler = registry.Find("a.txt");
        };

        Assert.IsFalse(registry.Close(open.Id).IsSuccess);
        Assert.IsEmpty(closed, "a refused close closes nothing");

        Assert.IsTrue(registry.Close(open.Id, DirtyClosePolicy.Discard).IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, registry.Close(open.Id, DirtyClosePolicy.Discard).Error!.Code);

        Assert.HasCount(1, closed);
        Assert.AreSame(open, closed[0]);
        Assert.IsNull(foundByHandler, "the handler runs after the document left the registry and may call back into it");
    }

    private static void Edit(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private static DocumentRegistry Registry(TempWorkspace workspace) =>
        new(WorkspaceRoot.Open(workspace.PathOf("proj")).Value);
}
