using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-052: file and directory creation inside the root only, never over existing entries.</summary>
[TestClass]
public sealed class CreateTests
{
    [TestMethod]
    public void CreateFile_NestedPath_CreatesParentsAndContent()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        var operations = Operations(temp);

        var created = operations.CreateFile("src/new/Program.cs", "class P {}\n");

        Assert.IsTrue(created.IsSuccess, created.Error?.ToString());
        Assert.AreEqual(("src/new/Program.cs", FileEntryKind.File, 11L), (created.Value.Path.Value, created.Value.Kind, created.Value.Length));
        Assert.AreEqual("class P {}\n", File.ReadAllText(temp.PathOf("proj/src/new/Program.cs")));
    }

    [TestMethod]
    public void CreateDirectory_NestedPath_CreatesAllLevels()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");

        var created = Operations(temp).CreateDirectory("a/b/c");

        Assert.AreEqual(FileEntryKind.Directory, created.Value.Kind);
        Assert.IsTrue(Directory.Exists(temp.PathOf("proj/a/b/c")));
    }

    [TestMethod]
    [DataRow("existing.txt", false, DisplayName = "file over file")]
    [DataRow("existing.txt", true, DisplayName = "directory over file")]
    [DataRow("dir", false, DisplayName = "file over directory")]
    [DataRow("dir", true, DisplayName = "directory over directory")]
    public void Create_OverExistingEntry_IsRejectedAndLeavesItIntact(string path, bool directory)
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/existing.txt", "keep");
        temp.WriteText("proj/dir/inner.txt", "keep");
        var operations = Operations(temp);

        var result = directory ? operations.CreateDirectory(path) : operations.CreateFile(path, "new");

        Assert.AreEqual(ErrorCodes.AlreadyExists, result.Error!.Code);
        Assert.AreEqual("keep", File.ReadAllText(temp.PathOf("proj/existing.txt")));
        Assert.AreEqual("keep", File.ReadAllText(temp.PathOf("proj/dir/inner.txt")));
    }

    [TestMethod]
    [DataRow("../escape.txt")]
    [DataRow("a/../../escape.txt")]
    [DataRow("")]
    public void Create_EscapeOrRootPath_IsRejectedWithoutCreatingAnything(string path)
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        var operations = Operations(temp);

        Assert.IsFalse(operations.CreateFile(path).IsSuccess);
        Assert.IsFalse(operations.CreateDirectory(path).IsSuccess);
        Assert.IsFalse(File.Exists(temp.PathOf("escape.txt")));
        Assert.IsEmpty(Directory.GetFileSystemEntries(temp.PathOf("proj")));
    }

    [TestMethod]
    public void Create_AbsolutePathOutsideRoot_IsRejected()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        var outside = temp.PathOf("outside.txt");

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, Operations(temp).CreateFile(outside).Error!.Code);
        Assert.IsFalse(File.Exists(outside));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Create_ThroughSymlinkedDirectoryPointingOutside_IsRejected()
    {
        using var temp = TempWorkspace.Create();
        temp.CreateDirectory("proj");
        temp.CreateDirectory("elsewhere");
        Directory.CreateSymbolicLink(temp.PathOf("proj/link"), temp.PathOf("elsewhere"));

        var result = Operations(temp).CreateFile("link/sneaky.txt");

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, result.Error!.Code);
        Assert.IsEmpty(Directory.GetFileSystemEntries(temp.PathOf("elsewhere")));
    }

    [TestMethod]
    public void Create_InsideAnExistingFile_IsRejectedAsInvalid()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.txt", "a");

        Assert.AreEqual(ErrorCodes.InvalidArgument, Operations(temp).CreateFile("a.txt/b/c.txt").Error!.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, Operations(temp).CreateDirectory("a.txt/d").Error!.Code);
    }

    private static FileOperations Operations(TempWorkspace temp)
    {
        var root = WorkspaceRoot.Open(temp.PathOf("proj")).Value;
        return new FileOperations(root, new DocumentRegistry(root));
    }
}
