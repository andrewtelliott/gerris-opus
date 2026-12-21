using Gerris.Core.Paths;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-079: a workspace exposes its watcher batches as <see cref="Workspace.FilesChanged"/>, never after close.</summary>
[TestClass]
public sealed class WorkspaceFilesChangedTests
{
    [TestMethod]
    public async Task FilesChanged_FileCreatedUnderRoot_RaisedOnAWatcherThreadWithTheChange()
    {
        using var temp = TempWorkspace.Create();
        var service = new WorkspaceService();
        var workspace = service.Open(temp.Root).Value;
        var delivered = new TaskCompletionSource<(IReadOnlyList<FileChange> Batch, bool OnPoolThread)>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnBatch(IReadOnlyList<FileChange> batch)
        {
            if (batch.Any(change => change.Path.Value == "live.txt"))
            {
                delivered.TrySetResult((batch, Thread.CurrentThread.IsThreadPoolThread));
            }
        }

        workspace.FilesChanged += OnBatch;
        try
        {
            // The OS stream may start after the first write; retry until a batch arrives, bounded overall.
            for (var attempt = 0; attempt < 15 && !delivered.Task.IsCompleted; attempt++)
            {
                temp.WriteText("live.txt", attempt.ToString());
                await delivered.Task.WaitAsync(TimeSpan.FromSeconds(2)).ContinueWith(_ => { }, TaskScheduler.Default);
            }

            var result = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsTrue(result.OnPoolThread, "the batch is raised off the caller's thread");
            Assert.IsTrue(result.Batch.Any(change => change.Kind == FileChangeKind.Created || change.Kind == FileChangeKind.Changed));
        }
        finally
        {
            workspace.FilesChanged -= OnBatch;
            service.Close();
        }
    }

    [TestMethod]
    public void Deliver_AfterClose_RaisesNothing()
    {
        using var temp = TempWorkspace.Create();
        var service = new WorkspaceService();
        var workspace = service.Open(temp.Root, watch: false).Value;
        var raised = 0;
        workspace.FilesChanged += _ => raised++;
        service.Close();

        workspace.Deliver([new FileChange(FileChangeKind.Created, WorkspacePath.Parse("late.txt", workspace.Root.Rules))]);

        Assert.AreEqual(0, raised, "a batch delivered after close must not reach subscribers");
    }
}
