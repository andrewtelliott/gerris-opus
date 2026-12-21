using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Workspaces;

/// <summary>G-248: rename stays in the entry's folder, takes a single name, and refuses collisions.</summary>
[TestClass]
public sealed class RenameTests
{
    [TestMethod]
    public void Rename_FileInFolder_MovesWithinSameFolder()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("src/old.cs", "class Old {}");
        var operations = Operations(temp);

        var renamed = operations.Rename("src/old.cs", "New.cs");

        Assert.IsTrue(renamed.IsSuccess, renamed.Error?.ToString());
        Assert.AreEqual("src/New.cs", renamed.Value.Path.Value);
        Assert.AreEqual("class Old {}", File.ReadAllText(temp.PathOf("src/New.cs")));
        Assert.IsFalse(File.Exists(temp.PathOf("src/old.cs")));
    }

    [TestMethod]
    public void Rename_ToExistingName_AlreadyExistsAndNothingChanges()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        temp.WriteText("b.txt", "B");

        var refused = Operations(temp).Rename("a.txt", "b.txt");

        Assert.AreEqual(ErrorCodes.AlreadyExists, refused.Error!.Code);
        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("a.txt")));
        Assert.AreEqual("B", File.ReadAllText(temp.PathOf("b.txt")));
    }

    [TestMethod]
    public void Rename_NameIsNotASingleName_InvalidArgumentAndNothingChanges()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("a.txt", "A");
        var operations = Operations(temp);

        foreach (var name in new[] { "", ".", "..", "sub/x.txt", "sub\\x.txt" })
        {
            Assert.AreEqual(ErrorCodes.InvalidArgument, operations.Rename("a.txt", name).Error!.Code, $"name '{name}'");
        }

        Assert.AreEqual("A", File.ReadAllText(temp.PathOf("a.txt")));
    }

    [TestMethod]
    public void Rename_PathEscapingWorkspace_OutsideWorkspace()
    {
        using var temp = TempWorkspace.Create();

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, Operations(temp).Rename("../outside.txt", "x.txt").Error!.Code);
    }

    private static FileOperations Operations(TempWorkspace temp)
    {
        var root = WorkspaceRoot.Open(temp.Root).Value;
        return new FileOperations(root, new DocumentRegistry(root));
    }
}
