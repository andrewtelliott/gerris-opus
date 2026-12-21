using System.Runtime.Versioning;
using System.Text;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Text;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Documents;

/// <summary>G-042: atomic save; external modification blocks overwrite; failures preserve the original.</summary>
[TestClass]
public sealed class SaveTests
{
    [TestMethod]
    [TestCategory("Integration")]
    public void Save_EditedDocument_WritesExactContentPreservesFormatAndClearsDirty()
    {
        using var fixture = Fixture.Create("a.txt", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("one\r\ntwo\r\n")]);
        var open = fixture.Registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(5, "1.5\r\n"));

        var saved = fixture.Registry.Save(open.Id);

        Assert.IsTrue(saved.IsSuccess, saved.Error?.ToString());
        CollectionAssert.AreEqual(new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("one\r\n1.5\r\ntwo\r\n")).ToArray(), File.ReadAllBytes(fixture.FilePath));
        Assert.IsFalse(open.Document.IsDirty);
        Assert.AreEqual(saved.Value, open.DiskStamp);
        Assert.IsEmpty(fixture.TempLeftovers());
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_FileModifiedExternally_RefusesAndKeepsExternalContent_ForceOverwrites()
    {
        using var fixture = Fixture.Create("a.txt", Encoding.UTF8.GetBytes("original"));
        var open = fixture.Registry.Open("a.txt").Value;
        Edit(open.Document, TextEdit.Insert(8, " + mine"));
        File.WriteAllText(fixture.FilePath, "changed by another program");
        File.SetLastWriteTimeUtc(fixture.FilePath, DateTime.UtcNow.AddSeconds(5));

        var refused = fixture.Registry.Save(open.Id);

        Assert.AreEqual(ErrorCodes.Conflict, refused.Error!.Code);
        Assert.AreEqual("changed by another program", File.ReadAllText(fixture.FilePath));
        Assert.IsTrue(open.Document.IsDirty, "The unsaved edit must survive the refused save.");

        var forced = fixture.Registry.Save(open.Id, force: true);
        Assert.IsTrue(forced.IsSuccess);
        Assert.AreEqual("original + mine", File.ReadAllText(fixture.FilePath));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_FileDeletedExternally_RefusesWithoutRecreating()
    {
        using var fixture = Fixture.Create("a.txt", Encoding.UTF8.GetBytes("x"));
        var open = fixture.Registry.Open("a.txt").Value;
        File.Delete(fixture.FilePath);

        Assert.AreEqual(ErrorCodes.Conflict, fixture.Registry.Save(open.Id).Error!.Code);
        Assert.IsFalse(File.Exists(fixture.FilePath));
    }

    [TestMethod]
    [TestCategory("Integration")]
    public void Save_WriteFailsPartwayThrough_PreservesOriginalAndLeavesNoTempFile()
    {
        var original = Encoding.UTF8.GetBytes(new string('k', 200_000));
        using var fixture = Fixture.Create("big.txt", original);
        var open = fixture.Registry.Open("big.txt").Value;
        // Splitting the emoji leaves an unpaired surrogate at the very end: the strict encoder fails after it has
        // already written ~200 KB of the temporary file, i.e. a genuine mid-write failure.
        Edit(open.Document, TextEdit.Insert(open.Document.Snapshot.Length, "😀"));
        Edit(open.Document, TextEdit.Delete(open.Document.Snapshot.Length - 1, 1));

        var result = fixture.Registry.Save(open.Id);

        Assert.IsFalse(result.IsSuccess);
        CollectionAssert.AreEqual(original, File.ReadAllBytes(fixture.FilePath));
        Assert.IsEmpty(fixture.TempLeftovers());
        Assert.IsTrue(open.Document.IsDirty);
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Save_DirectoryNotWritable_FailsAndPreservesOriginal()
    {
        using var fixture = Fixture.Create("locked/a.txt", Encoding.UTF8.GetBytes("keep me"));
        var open = fixture.Registry.Open("locked/a.txt").Value;
        Edit(open.Document, TextEdit.Insert(0, "lost? "));
        var directory = Path.GetDirectoryName(fixture.FilePath)!;
        File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = fixture.Registry.Save(open.Id);

            Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
            Assert.AreEqual("keep me", File.ReadAllText(fixture.FilePath));
        }
        finally
        {
            File.SetUnixFileMode(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [TestMethod]
    [TestCategory("Integration")]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Save_PreservesUnixPermissionsAndWritesThroughSymlinkToTarget()
    {
        using var fixture = Fixture.Create("real.txt", Encoding.UTF8.GetBytes("v1"));
        File.SetUnixFileMode(fixture.FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var link = Path.Combine(Path.GetDirectoryName(fixture.FilePath)!, "link.txt");
        File.CreateSymbolicLink(link, "real.txt");
        var open = fixture.Registry.Open("link.txt").Value;
        Edit(open.Document, TextEdit.Insert(2, "+v2"));

        Assert.IsTrue(fixture.Registry.Save(open.Id).IsSuccess);

        Assert.AreEqual("v1+v2", File.ReadAllText(fixture.FilePath));
        Assert.AreEqual("real.txt", new FileInfo(link).LinkTarget, "The link itself must survive the save.");
        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead, File.GetUnixFileMode(fixture.FilePath));
    }

    private static void Edit(Document document, params TextEdit[] edits) =>
        Assert.IsTrue(document.ApplyEdits(document.Version, edits).IsSuccess);

    private sealed class Fixture : IDisposable
    {
        private readonly TempWorkspace _workspace;

        private Fixture(TempWorkspace workspace, DocumentRegistry registry, string filePath)
        {
            _workspace = workspace;
            Registry = registry;
            FilePath = filePath;
        }

        public DocumentRegistry Registry { get; }

        public string FilePath { get; }

        public static Fixture Create(string relative, byte[] content)
        {
            var workspace = TempWorkspace.Create();
            workspace.WriteBytes("proj/" + relative, content);
            var root = WorkspaceRoot.Open(workspace.PathOf("proj")).Value;
            return new Fixture(workspace, new DocumentRegistry(root), root.Resolve(relative).Value.Absolute.Value);
        }

        public IReadOnlyList<string> TempLeftovers() =>
            [.. Directory.EnumerateFiles(Path.GetDirectoryName(FilePath)!, "*.tmp")];

        public void Dispose() => _workspace.Dispose();
    }
}
