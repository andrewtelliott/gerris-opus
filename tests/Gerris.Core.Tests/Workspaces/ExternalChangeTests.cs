using System.Collections.Concurrent;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-057: external edits reload clean documents and raise conflicts for dirty ones, never losing text.</summary>
[TestClass]
public sealed class ExternalChangeTests
{
    [TestMethod]
    public void Handle_CleanDocumentChangedOnDisk_ReloadsAndReports()
    {
        using var fixture = Fixture.Create(("a.txt", "v1"));
        var open = fixture.Documents.Open("a.txt").Value;
        var version = open.Document.Version;
        fixture.WriteExternally("a.txt", "v2 from another program");

        fixture.Monitor.Handle([Change(FileChangeKind.Changed, "a.txt")]);

        Assert.AreEqual("v2 from another program", open.Document.Snapshot.GetText());
        Assert.IsGreaterThan(version.Value, open.Document.Version.Value);
        Assert.AreEqual("a.txt:Reloaded", fixture.Events());
    }

    [TestMethod]
    public void Handle_DirtyDocumentChangedOnDisk_RaisesConflictAndKeepsUnsavedText()
    {
        using var fixture = Fixture.Create(("a.txt", "v1"));
        var open = fixture.Documents.Open("a.txt").Value;
        open.Document.ApplyEdits(open.Document.Version, [TextEdit.Insert(2, " + my unsaved work")]);
        var version = open.Document.Version;
        fixture.WriteExternally("a.txt", "v2 from another program");

        fixture.Monitor.Handle([Change(FileChangeKind.Changed, "a.txt")]);

        Assert.AreEqual("a.txt:Conflict(unsaved_changes)", fixture.Events());
        Assert.AreEqual("v1 + my unsaved work", open.Document.Snapshot.GetText());
        Assert.AreEqual(version, open.Document.Version);
        Assert.IsTrue(open.Document.IsDirty);
        Assert.AreEqual(ErrorCodes.Conflict, fixture.Documents.Save(open.Id).Error!.Code, "A plain save must not overwrite the external change.");
        Assert.AreEqual("v2 from another program", File.ReadAllText(fixture.Path("a.txt")));

        fixture.Monitor.Handle([Change(FileChangeKind.Changed, "a.txt")]);
        Assert.AreEqual(string.Empty, fixture.Events(), "The same disk state is reported once.");
    }

    [TestMethod]
    public void Handle_OwnAtomicSave_IsNotTreatedAsExternal()
    {
        using var fixture = Fixture.Create(("a.txt", "v1"));
        var open = fixture.Documents.Open("a.txt").Value;
        open.Document.ApplyEdits(open.Document.Version, [TextEdit.Insert(2, "!")]);
        fixture.Documents.Save(open.Id);
        var version = open.Document.Version;

        fixture.Monitor.Handle([Change(FileChangeKind.Created, "a.txt"), new FileChange(FileChangeKind.Renamed, P("a.txt"), P(".a.txt.gerris-1.tmp"))]);

        Assert.AreEqual(string.Empty, fixture.Events());
        Assert.AreEqual(version, open.Document.Version);
    }

    [TestMethod]
    public void Handle_FileOrParentDirectoryDeleted_ReportsOnceAndKeepsDocumentOpen()
    {
        using var fixture = Fixture.Create(("dir/a.txt", "keep me"));
        var open = fixture.Documents.Open("dir/a.txt").Value;
        Directory.Delete(fixture.Path("dir"), recursive: true);

        fixture.Monitor.Handle([Change(FileChangeKind.Deleted, "dir")]);
        fixture.Monitor.Handle([new FileChange(FileChangeKind.Rescan, WorkspacePath.Root)]);

        Assert.AreEqual("dir/a.txt:DeletedOnDisk", fixture.Events());
        Assert.AreSame(open, fixture.Documents.Find("dir/a.txt"));
        Assert.AreEqual("keep me", open.Document.Snapshot.GetText());
    }

    [TestMethod]
    public void Handle_CleanDocumentNowUndecodable_RaisesConflictInsteadOfReloading()
    {
        using var fixture = Fixture.Create(("a.txt", "text"));
        var open = fixture.Documents.Open("a.txt").Value;
        File.WriteAllBytes(fixture.Path("a.txt"), [0x00, 0xFF, 0x00, 0x01]);

        fixture.Monitor.Handle([Change(FileChangeKind.Changed, "a.txt")]);

        StringAssert.StartsWith(fixture.Events(), "a.txt:Conflict(");
        Assert.AreEqual("text", open.Document.Snapshot.GetText());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void RealWatcher_ExternalWriteToOpenCleanDocument_ReloadsAutomatically()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/live.txt", "before");
        var root = WorkspaceRoot.Open(temp.PathOf("proj")).Value;
        var documents = new DocumentRegistry(root);
        var open = documents.Open("live.txt").Value;
        using var watcher = new WorkspaceWatcher(root, TimeSpan.FromMilliseconds(100));
        using var monitor = new ExternalChangeMonitor(documents, watcher);
        var events = new BlockingCollection<ExternalChange>();
        monitor.Changed += events.Add;
        Thread.Sleep(300);

        File.WriteAllText(temp.PathOf("proj/live.txt"), "after (external)");

        Assert.IsTrue(events.TryTake(out var change, TimeSpan.FromSeconds(10)), "No external change was reported.");
        Assert.AreEqual(ExternalChangeKind.Reloaded, change.Kind);
        Assert.AreEqual("after (external)", open.Document.Snapshot.GetText());
    }

    private static FileChange Change(FileChangeKind kind, string path) => new(kind, P(path));

    private static WorkspacePath P(string path) => WorkspacePath.Parse(path, PathRules.Default);

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _temp;
        private readonly ConcurrentQueue<ExternalChange> _events = new();

        private Fixture(TempWorkspace temp, WorkspaceRoot root)
        {
            _temp = temp;
            Documents = new DocumentRegistry(root);
            Monitor = new ExternalChangeMonitor(Documents, watcher: null);
            Monitor.Changed += _events.Enqueue;
        }

        public DocumentRegistry Documents { get; }

        public ExternalChangeMonitor Monitor { get; }

        public static Fixture Create(params (string Path, string Text)[] files)
        {
            var temp = TempWorkspace.Create();
            foreach (var (path, text) in files)
            {
                temp.WriteText("proj/" + path, text);
            }

            return new Fixture(temp, WorkspaceRoot.Open(temp.PathOf("proj")).Value);
        }

        public string Path(string relative) => _temp.PathOf("proj/" + relative);

        public void WriteExternally(string relative, string text)
        {
            File.WriteAllText(Path(relative), text);
            File.SetLastWriteTimeUtc(Path(relative), DateTime.UtcNow.AddSeconds(5));
        }

        /// <summary>Events since the last call, as "path:Kind(detail)".</summary>
        public string Events()
        {
            var drained = new List<string>();
            while (_events.TryDequeue(out var e))
            {
                drained.Add($"{e.Id}:{e.Kind}{(e.Kind == ExternalChangeKind.Conflict ? $"({e.Detail})" : string.Empty)}");
            }

            return string.Join("; ", drained);
        }

        public void Dispose()
        {
            Monitor.Dispose();
            _temp.Dispose();
        }
    }
}
