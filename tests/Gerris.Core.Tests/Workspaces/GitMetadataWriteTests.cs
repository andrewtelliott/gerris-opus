using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-288: writes into a `.git` directory are refused by the workspace services, whatever the spelling or link.</summary>
[TestClass]
public sealed class GitMetadataWriteTests
{
    [TestMethod]
    [DataRow(".git/hooks/pre-commit")]
    [DataRow(".GIT/hooks/pre-commit")]
    [DataRow(".Git./hooks/pre-commit")]
    [DataRow(".git")]
    public void CreateFile_GitMetadataSpelling_IsRefusedAndWritesNothing(string path)
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj/.git/hooks");
        var before = Entries(temp);

        var created = Operations(temp, out _).CreateFile(path, "#!/bin/sh\n");

        Assert.AreEqual(ErrorCodes.PermissionDenied, created.Error?.Code);
        CollectionAssert.AreEqual(before, Entries(temp));
    }

    [TestMethod]
    public void CreateFile_ThroughSymlinkIntoGit_IsRefusedAndWritesNothing()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj/.git/hooks");
        File.CreateSymbolicLink(temp.PathOf("proj/hooks"), temp.PathOf("proj/.git/hooks"));
        var before = Entries(temp);

        var created = Operations(temp, out _).CreateFile("hooks/pre-commit", "#!/bin/sh\n");

        Assert.AreEqual(ErrorCodes.PermissionDenied, created.Error?.Code);
        CollectionAssert.AreEqual(before, Entries(temp));
    }

    [TestMethod]
    public void Move_FileIntoGitDirectory_IsRefusedAndSourceStays()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj/.git");
        temp.WriteText("proj/a.txt", "payload");

        var moved = Operations(temp, out _).Move("a.txt", ".git/a.txt");

        Assert.AreEqual(ErrorCodes.PermissionDenied, moved.Error?.Code);
        Assert.AreEqual("payload", File.ReadAllText(temp.PathOf("proj/a.txt")));
        Assert.IsFalse(File.Exists(temp.PathOf("proj/.git/a.txt")));
    }

    [TestMethod]
    public void Move_FileOutOfGitDirectory_IsRefusedAndConfigStays()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.git/config", "[core]\n");

        var moved = Operations(temp, out _).Move(".GIT/config", "config");

        Assert.AreEqual(ErrorCodes.PermissionDenied, moved.Error?.Code);
        Assert.AreEqual("[core]\n", File.ReadAllText(temp.PathOf("proj/.git/config")));
        Assert.IsFalse(File.Exists(temp.PathOf("proj/config")));
    }

    [TestMethod]
    public void Copy_FileIntoGitDirectory_IsRefusedAndWritesNothing()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj/.git");
        temp.WriteText("proj/a.txt", "payload");
        var before = Entries(temp);

        var copied = Operations(temp, out _).Copy("a.txt", ".git/copy.txt");

        Assert.AreEqual(ErrorCodes.PermissionDenied, copied.Error?.Code);
        CollectionAssert.AreEqual(before, Entries(temp));
    }

    [TestMethod]
    public void Delete_GitDirectoryRecursively_IsRefusedAndStays()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.git/HEAD", "ref: refs/heads/main\n");
        var before = Entries(temp);

        var deleted = Operations(temp, out _).Delete(".git", recursive: true);

        Assert.AreEqual(ErrorCodes.PermissionDenied, deleted.Error?.Code);
        CollectionAssert.AreEqual(before, Entries(temp));
    }

    [TestMethod]
    public void Save_DocumentInsideGitDirectory_IsRefusedAndFileUnchanged()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/.git/config", "[core]\n");
        Operations(temp, out var documents);
        var open = documents.Open(".git/config").Value;

        var saved = documents.Save(open.Id, force: true);

        Assert.AreEqual(ErrorCodes.PermissionDenied, saved.Error?.Code);
        Assert.AreEqual("[core]\n", File.ReadAllText(temp.PathOf("proj/.git/config")));
    }

    [TestMethod]
    public void SaveAs_IntoGitDirectory_IsRefusedAndNothingWritten()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj/.git");
        temp.WriteText("proj/a.txt", "payload");
        Operations(temp, out var documents);
        var open = documents.Open("a.txt").Value;

        var saved = documents.SaveAs(open.Id, ".git/a.txt");

        Assert.AreEqual(ErrorCodes.PermissionDenied, saved.Error?.Code);
        Assert.IsFalse(File.Exists(temp.PathOf("proj/.git/a.txt")));
        Assert.AreEqual("payload", File.ReadAllText(temp.PathOf("proj/a.txt")));
    }

    private static FileOperations Operations(TempWorkspace temp, out DocumentRegistry documents)
    {
        var root = WorkspaceRoot.Open(temp.PathOf("proj")).Value;
        documents = new DocumentRegistry(root);
        return new FileOperations(root, documents);
    }

    private static List<string> Entries(TempWorkspace temp) =>
        Directory.EnumerateFileSystemEntries(temp.PathOf("proj"), "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(temp.PathOf("proj"), path))
            .Order(StringComparer.Ordinal)
            .ToList();
}
