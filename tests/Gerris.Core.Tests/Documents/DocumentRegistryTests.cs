using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-036: one live document per canonical file, reused without reloading.</summary>
[TestClass]
public sealed class DocumentRegistryTests
{
    [TestMethod]
    public void Open_EquivalentSpellings_ReturnSameDocumentAndLoadOnce()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/src/App.cs", "class App {}");
        Directory.CreateSymbolicLink(workspace.PathOf("proj/alias"), workspace.PathOf("proj/src"));
        var (registry, loads) = Create(workspace);

        var first = registry.Open("src/App.cs").Value;
        string[] spellings = ["./src/App.cs", "src//App.cs", "src/x/../App.cs", Path.Combine(registry.Root.Path.Value, "src", "App.cs"), "alias/App.cs"];
        var others = spellings.Select(s => registry.Open(s).Value).ToList();

        Assert.IsTrue(others.All(o => ReferenceEquals(o, first)), "Every spelling must reach the same open document.");
        Assert.AreEqual(1, loads.Count);
        Assert.HasCount(1, registry.OpenDocuments);
    }

    [TestMethod]
    public void Open_DifferentCaseOnCaseInsensitiveVolume_ReturnsSameDocument()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/Readme.md", "# hi");
        var (registry, loads) = Create(workspace);
        if (registry.Root.Rules.Case != PathCaseSensitivity.Insensitive)
        {
            Assert.Inconclusive("Temp volume is case-sensitive; this platform-specific check does not apply here.");
        }

        Assert.AreSame(registry.Open("Readme.md").Value, registry.Open("README.MD").Value);
        Assert.AreEqual(1, loads.Count);
    }

    [TestMethod]
    public void Open_AfterLiveEdit_ReturnsEditedBufferAndVersionNotDiskContent()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.txt", "disk");
        var (registry, loads) = Create(workspace);

        var opened = registry.Open("a.txt").Value;
        opened.Document.InsertNewline(4);
        var again = registry.Open("a.txt").Value;

        Assert.AreSame(opened.Document, again.Document);
        Assert.AreEqual(2, again.Document.Version.Value);
        StringAssert.StartsWith(again.Document.Snapshot.GetText(), "disk");
        Assert.AreNotEqual("disk", again.Document.Snapshot.GetText());
        Assert.AreEqual(1, loads.Count);
    }

    [TestMethod]
    public void Open_ConcurrentlyFromManyThreads_LoadsExactlyOnce()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/shared.cs", "shared");
        var (registry, loads) = Create(workspace, slowLoad: true);

        var results = new OpenDocument[48];
        Parallel.For(0, results.Length, i => results[i] = registry.Open(i % 2 == 0 ? "shared.cs" : "./shared.cs").Value);

        Assert.AreEqual(1, loads.Count);
        Assert.IsTrue(results.All(r => ReferenceEquals(r, results[0])));
    }

    [TestMethod]
    public void Open_DifferentFiles_AreDistinctDocuments()
    {
        using var workspace = TempWorkspace.Create();
        workspace.WriteText("proj/a.cs", "a");
        workspace.WriteText("proj/b.cs", "b");
        var (registry, loads) = Create(workspace);

        Assert.AreNotSame(registry.Open("a.cs").Value, registry.Open("b.cs").Value);
        Assert.AreEqual(2, loads.Count);
    }

    [TestMethod]
    public void Open_MissingOrOutsideOrFailedLoad_ReturnsErrorAndDoesNotCacheFailure()
    {
        using var workspace = TempWorkspace.Create();
        workspace.CreateDirectory("proj");
        var (registry, loads) = Create(workspace);

        Assert.AreEqual(ErrorCodes.NotFound, registry.Open("later.cs").Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, registry.Open("../escape.cs").Error!.Code);
        workspace.WriteText("proj/later.cs", "now exists");
        var retried = registry.Open("later.cs");

        Assert.IsTrue(retried.IsSuccess, "A failed open must not be cached.");
        Assert.AreEqual("now exists", retried.Value.Document.Snapshot.GetText());
    }

    private static (DocumentRegistry Registry, List<string> Loads) Create(TempWorkspace workspace, bool slowLoad = false)
    {
        var loads = new List<string>();
        var root = WorkspaceRoot.Open(workspace.PathOf("proj")).Value;
        var registry = new DocumentRegistry(root, load: (path, limits) =>
        {
            lock (loads)
            {
                loads.Add(path);
            }

            if (slowLoad)
            {
                Thread.Yield();
            }

            return DocumentLoader.Load(path, limits);
        });
        return (registry, loads);
    }
}
