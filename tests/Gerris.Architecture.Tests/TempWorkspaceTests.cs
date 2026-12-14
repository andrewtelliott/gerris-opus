using System.Collections.Concurrent;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-014: the shared temporary-workspace fixture is isolated and cleans up after itself.</summary>
[TestClass]
public sealed class TempWorkspaceTests
{
    [TestMethod]
    public void Create_ManyParallelInstances_NeverShareRootsOrFiles()
    {
        var workspaces = new ConcurrentBag<TempWorkspace>();
        try
        {
            Parallel.For(0, 64, i =>
            {
                var workspace = TempWorkspace.Create();
                workspaces.Add(workspace);
                workspace.WriteText("same/name.txt", $"content-{i}");
            });

            var roots = workspaces.Select(w => w.Root).ToList();
            Assert.HasCount(64, roots.Distinct(StringComparer.Ordinal).ToList());
            var contents = workspaces.Select(w => File.ReadAllText(w.PathOf("same/name.txt"))).ToList();
            CollectionAssert.AreEquivalent(Enumerable.Range(0, 64).Select(i => $"content-{i}").ToList(), contents);
            Assert.IsFalse(roots.Any(a => roots.Any(b => a != b && b.StartsWith(a + Path.DirectorySeparatorChar, StringComparison.Ordinal))),
                "A workspace root is nested inside another workspace root.");
        }
        finally
        {
            foreach (var workspace in workspaces)
            {
                workspace.Dispose();
            }
        }
    }

    [TestMethod]
    public void Dispose_TreeWithReadOnlyEntries_RemovesEverythingCreated()
    {
        var workspace = TempWorkspace.Create();
        var file = workspace.WriteText("a/b/c.txt", "x");
        workspace.WriteBytes("bin/data.bin", [1, 2, 3]);
        workspace.CreateDirectory("empty/dir");
        File.SetAttributes(file, FileAttributes.ReadOnly);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(workspace.PathOf("a/b"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }

        workspace.Dispose();

        Assert.IsFalse(Directory.Exists(workspace.Root));
    }

    [TestMethod]
    public void Dispose_CalledTwice_IsSafe()
    {
        var workspace = TempWorkspace.Create();
        workspace.Dispose();
        workspace.Dispose();

        Assert.IsFalse(Directory.Exists(workspace.Root));
    }

    [TestMethod]
    [DataRow("../outside.txt")]
    [DataRow("a/../../outside.txt")]
    public void WriteText_PathEscapingRoot_IsRejectedWithoutWriting(string relative)
    {
        using var workspace = TempWorkspace.Create();
        var outside = Path.GetFullPath(Path.Combine(workspace.Root, relative));

        Assert.ThrowsExactly<ArgumentException>(() => workspace.WriteText(relative, "x"));
        Assert.IsFalse(File.Exists(outside));
    }
}
