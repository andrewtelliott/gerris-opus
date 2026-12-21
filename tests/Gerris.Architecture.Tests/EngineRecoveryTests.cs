using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.Headless;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-321: the engine owns the recovery journal for its data directory and tracks every document it opens.</summary>
[TestClass]
public sealed class EngineRecoveryTests
{
    [TestMethod]
    public void Engine_EditedDocument_IsJournaledUntilCleanShutdown()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "on disk");
        var data = Path.Combine(temp.Root, "data");
        var engine = HeadlessHost.CreateEngine(data);
        Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj")).IsSuccess);
        var document = engine.Workspaces.Current!.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);

        engine.Recovery!.Flush();
        Assert.AreEqual(1, EntryFiles(data).Length);

        engine.Dispose();

        Assert.IsEmpty(EntryFiles(data));
        using var next = HeadlessHost.CreateEngine(data);
        Assert.IsEmpty(next.Recovery!.Recoverable);
    }

    [TestMethod]
    public void Engine_SecondEngineOnSameDataDirectory_HasItsOwnJournalAndLeavesLiveSessionAlone()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "on disk");
        var data = Path.Combine(temp.Root, "data");
        using var first = HeadlessHost.CreateEngine(data);
        Assert.IsTrue(first.Workspaces.Open(temp.PathOf("proj")).IsSuccess);
        var document = first.Workspaces.Current!.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);
        first.Recovery!.Flush();

        using (var second = HeadlessHost.CreateEngine(data))
        {
            Assert.IsNull(second.RecoveryError);
            Assert.IsNotNull(second.Recovery);
            Assert.AreEqual(0, second.Recovery.Recoverable.Count);
        }

        Assert.AreEqual(1, EntryFiles(data).Length);
        Assert.IsNotNull(first.Recovery);
    }

    [TestMethod]
    public void Engine_JournalFiles_AreOwnerOnly()
    {
        // Unix file modes do not exist on Windows: the test is about macOS and Linux only.
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "on disk");
        var data = Path.Combine(temp.Root, "data");
        using var engine = HeadlessHost.CreateEngine(data);
        Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj")).IsSuccess);
        var document = engine.Workspaces.Current!.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);
        engine.Recovery!.Flush();

        var directory = Path.Combine(data, "recovery");
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(EntryFiles(data).Single()));
    }

    [TestMethod]
    public void Engine_LaterChoice_SurvivesCleanShutdownOfTheEngineThatOfferedIt()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "on disk");
        var data = Path.Combine(temp.Root, "data");
        var crashed = HeadlessHost.CreateEngine(data);
        Assert.IsTrue(crashed.Workspaces.Open(temp.PathOf("proj")).IsSuccess);
        var document = crashed.Workspaces.Current!.Documents.Open("a.txt").Value.Document;
        document.ApplyEdits(document.Version, [TextEdit.Insert(0, "unsaved ")]);
        crashed.Recovery!.Flush();
        crashed.Recovery!.Dispose();
        crashed.Dispose();

        using (var later = HeadlessHost.CreateEngine(data))
        {
            Assert.HasCount(1, later.Recovery!.Recoverable, "Offered at start.");
        }

        using var next = HeadlessHost.CreateEngine(data);
        Assert.IsTrue(next.Recovery!.PreviousSessionInterrupted);
        Assert.AreEqual("unsaved on disk", next.Recovery.ReadText(next.Recovery.Recoverable.Single()).Value);
    }

    [TestMethod]
    public void Engine_WithoutDataDirectory_HasNoJournal()
    {
        using var engine = HeadlessHost.CreateEngine();

        Assert.IsNull(engine.Recovery);
        Assert.IsNull(engine.RecoveryError);
    }

    private static string[] EntryFiles(string data)
    {
        var directory = Path.Combine(data, "recovery");
        return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.gerris-recovery", SearchOption.AllDirectories) : [];
    }
}
