using System.Collections.Concurrent;
using System.Diagnostics;
using Gerris.Core.Documents;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-059: closing a workspace releases its watcher, documents and owned providers; closing again is safe.</summary>
[TestClass]
public sealed class WorkspaceShutdownTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public void Close_StopsTheOwnedWatcher()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "v1");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj")).Value;
        Assert.IsNotNull(workspace.ExternalChanges, "Opening with watching (the default) owns a watcher and monitor.");
        var events = new BlockingCollection<ExternalChange>();
        workspace.ExternalChanges.Changed += events.Add;
        workspace.Documents.Open("a.txt");
        Thread.Sleep(300);

        File.WriteAllText(temp.PathOf("proj/a.txt"), "v2");
        Assert.IsTrue(events.TryTake(out var live, TimeSpan.FromSeconds(10)), "The watcher must be live while open.");
        Assert.AreEqual(ExternalChangeKind.Reloaded, live.Kind);

        Assert.IsTrue(service.Close().IsSuccess);
        File.WriteAllText(temp.PathOf("proj/a.txt"), "v3");

        Assert.IsFalse(events.TryTake(out _, TimeSpan.FromMilliseconds(800)), "No watcher activity after close.");
        Assert.IsEmpty(workspace.Documents.OpenDocuments);
    }

    [TestMethod]
    public void Close_TerminatesOwnedProviderProcess()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj"), watch: false).Value;
        using var process = Process.Start(FakeProcess.StartInfo("sleep-forever"))!;
        workspace.Own(new ProviderProcess(process));
        Assert.IsFalse(process.HasExited);

        Assert.IsTrue(service.Close().IsSuccess);

        Assert.IsTrue(process.WaitForExit(5_000), "The owned provider must be gone after the workspace closes.");
    }

    [TestMethod]
    public void Close_Repeated_IsSafeAndReleasesOnce()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");
        var service = new WorkspaceService();
        var workspace = service.Open(temp.PathOf("proj")).Value;
        var releases = 0;
        workspace.Own(new Callback(() => releases++));
        var document = workspace.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(1, "!")]);

        Assert.IsTrue(service.Close(DirtyClosePolicy.Discard).IsSuccess);
        Assert.IsTrue(service.Close().IsSuccess);
        Assert.IsTrue(service.Close(DirtyClosePolicy.Save).IsSuccess);

        Assert.AreEqual(1, releases);
        Assert.AreEqual("a", File.ReadAllText(temp.PathOf("proj/a.txt")), "Discard must not have written anything.");
    }

    private sealed class ProviderProcess(Process process) : IDisposable
    {
        public void Dispose()
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private sealed class Callback(Action action) : IDisposable
    {
        public void Dispose() => action();
    }
}
