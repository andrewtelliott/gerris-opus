using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.TestKit;
using Gerris.Tools.Execution;

namespace Gerris.Tools.Tests.Execution;

/// <summary>G-205: solutions, .NET projects and Node packages are discovered; ignored folders are skipped.</summary>
[TestClass]
public sealed class ProjectDiscoveryTests
{
    private static readonly string[] NestedFixture =
    [
        "App.slnx",
        "package.json",
        "README.md",
        "src/App/App.csproj",
        "src/App/Program.cs",
        "src/App/bin/Debug/Copied.csproj",
        "src/App/obj/Generated.csproj",
        "src/Lib/Lib.FSPROJ",
        "src/Legacy/Legacy.vbproj",
        "samples/Nested/Nested.sln",
        "samples/Nested/web/package.json",
        "samples/Nested/web/node_modules/dep/package.json",
        "node_modules/left/package.json",
        "node_modules/left/Left.csproj",
        ".git/hooks/Hook.sln",
        "tools/OLD.SLN",
        "tools/.csproj",
        "tools/package.json.bak",
        "tools/notes.sln.txt",
    ];

    private static readonly string[] NestedExpected =
    [
        "Solution App.slnx",
        "NodePackage package.json",
        "Solution samples/Nested/Nested.sln",
        "NodePackage samples/Nested/web/package.json",
        "DotNetProject src/App/App.csproj",
        "DotNetProject src/Legacy/Legacy.vbproj",
        "DotNetProject src/Lib/Lib.FSPROJ",
        "Solution tools/OLD.SLN",
    ];

    [TestMethod]
    public void Discover_NestedWorkspace_FindsEveryProjectAndNothingInIgnoredFolders()
    {
        using var temp = CreateWorkspace(NestedFixture);

        var result = Discover(temp).Value;

        CollectionAssert.AreEqual(NestedExpected, Describe(result));
        Assert.IsFalse(result.Truncated);
    }

    [TestMethod]
    public void Discover_OrderDoesNotDependOnCreationOrder()
    {
        using var forward = CreateWorkspace(NestedFixture);
        using var backward = CreateWorkspace([.. Enumerable.Reverse(NestedFixture)]);

        CollectionAssert.AreEqual(NestedExpected, Describe(Discover(backward).Value));
        CollectionAssert.AreEqual(Describe(Discover(forward).Value), Describe(Discover(backward).Value));
    }

    [TestMethod]
    public void Discover_Limit_ReturnsFirstProjectsAndFlagsTruncation()
    {
        using var temp = CreateWorkspace(NestedFixture);

        var limited = Discover(temp, maxProjects: 3).Value;
        var exact = Discover(temp, maxProjects: NestedExpected.Length).Value;

        CollectionAssert.AreEqual(NestedExpected[..3], Describe(limited));
        Assert.IsTrue(limited.Truncated);
        CollectionAssert.AreEqual(NestedExpected, Describe(exact));
        Assert.IsFalse(exact.Truncated, "A limit equal to the project count drops nothing.");
    }

    [TestMethod]
    public void Discover_EmptyWorkspace_ReturnsNoProjects()
    {
        using var temp = TempWorkspace.Create();

        var result = Discover(temp).Value;

        Assert.IsEmpty(result.Projects);
        Assert.IsFalse(result.Truncated);
    }

    [TestMethod]
    public void Discover_CancelledOrInvalidLimit_ReturnsTypedErrors()
    {
        using var temp = CreateWorkspace(NestedFixture);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var cancelled = Discover(temp, cancellationToken: cancellation.Token);
        var invalid = Discover(temp, maxProjects: 0);

        Assert.AreEqual(ErrorCodes.Cancelled, cancelled.Error?.Code);
        Assert.AreEqual(ErrorCodes.InvalidArgument, invalid.Error?.Code);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    public void Discover_SymlinkedDirectories_AreNotFollowed()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("ws/a/A.csproj", "<Project />");
        temp.WriteText("outside/Outside.csproj", "<Project />");
        Directory.CreateSymbolicLink(temp.PathOf("ws/a/loop"), temp.PathOf("ws"));
        Directory.CreateSymbolicLink(temp.PathOf("ws/escape"), temp.PathOf("outside"));
        File.CreateSymbolicLink(temp.PathOf("ws/Linked.csproj"), temp.PathOf("outside/Outside.csproj"));

        var root = WorkspaceRoot.Open(temp.PathOf("ws")).Value;
        var result = ProjectDiscovery.Discover(root, IgnoreRules.Default(root.Rules)).Value;

        CollectionAssert.AreEqual(new[] { "DotNetProject a/A.csproj" }, Describe(result));
    }

    private static TempWorkspace CreateWorkspace(string[] files, [System.Runtime.CompilerServices.CallerMemberName] string owner = "test")
    {
        var temp = TempWorkspace.Create(owner);
        foreach (var file in files)
        {
            temp.WriteText(file, "{}");
        }

        return temp;
    }

    private static OperationResult<ProjectDiscoveryResult> Discover(
        TempWorkspace temp, int maxProjects = ProjectDiscovery.DefaultMaxProjects, CancellationToken cancellationToken = default)
    {
        var root = WorkspaceRoot.Open(temp.Root).Value;
        return ProjectDiscovery.Discover(root, IgnoreRules.Default(root.Rules), maxProjects, cancellationToken);
    }

    private static string[] Describe(ProjectDiscoveryResult result) =>
        [.. result.Projects.Select(p => $"{p.Kind} {p.Path.Value}")];
}
