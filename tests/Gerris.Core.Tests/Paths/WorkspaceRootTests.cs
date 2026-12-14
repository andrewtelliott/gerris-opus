using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Paths;

/// <summary>G-024: confinement of client paths to the workspace root, with real symbolic links.</summary>
[TestClass]
public sealed class WorkspaceRootTests
{
    [TestMethod]
    [DataRow("src/a.cs")]
    [DataRow("./src/../src/a.cs")]
    [DataRow("src//a.cs")]
    public void Resolve_InternalRelativePaths_Succeed(string input)
    {
        using var fixture = Fixture.Create();

        var resolved = fixture.Root.Resolve(input);

        Assert.IsTrue(resolved.IsSuccess, resolved.Error?.ToString());
        Assert.AreEqual("src/a.cs", resolved.Value.Relative.Value);
        Assert.IsTrue(resolved.Value.Exists);
    }

    [TestMethod]
    public void Open_ThroughLinkedAlias_UsesCanonicalRootAndAcceptsAliasAbsolutePaths()
    {
        using var fixture = Fixture.Create();
        var alias = fixture.Temp.PathOf("alias-to-proj");
        Directory.CreateSymbolicLink(alias, fixture.Temp.PathOf("proj"));

        var root = WorkspaceRoot.Open(alias).Value;
        var viaAlias = root.Resolve(Path.Combine(alias, "src", "a.cs"));
        var viaCanonical = root.Resolve(Path.Combine(root.Path.Value, "src", "a.cs"));

        Assert.AreEqual(fixture.Root.Path, root.Path);
        Assert.AreEqual("src/a.cs", viaAlias.Value.Relative.Value);
        Assert.AreEqual("src/a.cs", viaCanonical.Value.Relative.Value);
    }

    [TestMethod]
    [DataRow("../outside/secret.txt")]
    [DataRow("src/../../outside/secret.txt")]
    [DataRow("src/../../../../../../etc/hosts")]
    public void Resolve_TraversalAboveRoot_IsRejected(string input)
    {
        using var fixture = Fixture.Create();

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve(input).Error!.Code);
    }

    [TestMethod]
    public void Resolve_AbsolutePathsOutsideAndSiblingPrefix_AreRejected()
    {
        using var fixture = Fixture.Create();
        var sibling = fixture.Temp.WriteText("proj-evil/secret.txt", "nope");

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve(sibling).Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve(fixture.Temp.PathOf("outside/secret.txt")).Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve(OperatingSystem.IsWindows() ? @"C:\Windows\win.ini" : "/etc/hosts").Error!.Code);
    }

    [TestMethod]
    public void Resolve_DirectoryLinkEscapingRoot_IsRejected()
    {
        using var fixture = Fixture.Create();
        Directory.CreateSymbolicLink(fixture.Temp.PathOf("proj/escape"), fixture.Temp.PathOf("outside"));

        var result = fixture.Root.Resolve("escape/secret.txt");

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, result.Error!.Code);
    }

    [TestMethod]
    public void Resolve_FileLinkAndRelativeLinkEscapingRoot_AreRejected()
    {
        using var fixture = Fixture.Create();
        File.CreateSymbolicLink(fixture.Temp.PathOf("proj/link.txt"), fixture.Temp.PathOf("outside/secret.txt"));
        Directory.CreateSymbolicLink(fixture.Temp.PathOf("proj/src/up"), "../../outside");

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve("link.txt").Error!.Code);
        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve("src/up/secret.txt").Error!.Code);
    }

    [TestMethod]
    public void Resolve_DanglingLinkTargetingOutside_IsRejectedEvenThoughTargetIsMissing()
    {
        using var fixture = Fixture.Create();
        File.CreateSymbolicLink(fixture.Temp.PathOf("proj/new-file.txt"), fixture.Temp.PathOf("outside/not-yet-created.txt"));

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve("new-file.txt").Error!.Code);
    }

    [TestMethod]
    public void Resolve_LinkLoop_FailsWithoutHanging()
    {
        using var fixture = Fixture.Create();
        File.CreateSymbolicLink(fixture.Temp.PathOf("proj/a"), "b");
        File.CreateSymbolicLink(fixture.Temp.PathOf("proj/b"), "a");

        var result = fixture.Root.Resolve("a/file.txt");

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        StringAssert.Contains(result.Error.Message, "symbolic links");
    }

    [TestMethod]
    public void Resolve_LinksStayingInsideRoot_SucceedWithCanonicalTarget()
    {
        using var fixture = Fixture.Create();
        File.CreateSymbolicLink(fixture.Temp.PathOf("proj/docs/alias.md"), "real.md");
        Directory.CreateSymbolicLink(fixture.Temp.PathOf("proj/linkdir"), fixture.Temp.PathOf("proj/src"));

        var file = fixture.Root.Resolve("docs/alias.md");
        var directory = fixture.Root.Resolve("linkdir/a.cs");

        Assert.AreEqual("docs/real.md", file.Value.Relative.Value);
        Assert.AreEqual("src/a.cs", directory.Value.Relative.Value);
        Assert.IsTrue(directory.Value.Exists);
    }

    [TestMethod]
    [DataRow("src/new.cs")]
    [DataRow("brand/new/dir/file.cs")]
    public void Resolve_NotYetExistingPathsInsideRoot_SucceedWithExistsFalse(string input)
    {
        using var fixture = Fixture.Create();

        var resolved = fixture.Root.Resolve(input);

        Assert.IsTrue(resolved.IsSuccess);
        Assert.AreEqual(input, resolved.Value.Relative.Value);
        Assert.IsFalse(resolved.Value.Exists);
    }

    [TestMethod]
    public void Resolve_RootItself_IsTheEmptyWorkspacePath()
    {
        using var fixture = Fixture.Create();

        Assert.IsTrue(fixture.Root.Resolve(".").Value.Relative.IsRoot);
        Assert.IsTrue(fixture.Root.Resolve(fixture.Root.Path.Value).Value.Relative.IsRoot);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    public void Resolve_JunctionEscapingRoot_IsRejected()
    {
        using var fixture = Fixture.Create();
        var junction = fixture.Temp.PathOf("proj/junction");
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false };
        foreach (var argument in new[] { "/c", "mklink", "/J", junction, fixture.Temp.PathOf("outside") })
        {
            psi.ArgumentList.Add(argument);
        }

        using (var mklink = System.Diagnostics.Process.Start(psi)!)
        {
            mklink.WaitForExit();
            Assert.AreEqual(0, mklink.ExitCode);
        }

        Assert.AreEqual(ErrorCodes.OutsideWorkspace, fixture.Root.Resolve(@"junction\secret.txt").Error!.Code);
    }

    private sealed class Fixture : IDisposable
    {
        private Fixture(TempWorkspace temp, WorkspaceRoot root)
        {
            Temp = temp;
            Root = root;
        }

        public TempWorkspace Temp { get; }

        public WorkspaceRoot Root { get; }

        /// <summary>temp/proj (the workspace) next to temp/outside/secret.txt.</summary>
        public static Fixture Create()
        {
            var temp = TempWorkspace.Create();
            temp.WriteText("proj/src/a.cs", "class A {}");
            temp.WriteText("proj/docs/real.md", "# real");
            temp.WriteText("outside/secret.txt", "secret");
            return new Fixture(temp, WorkspaceRoot.Open(temp.PathOf("proj")).Value);
        }

        public void Dispose() => Temp.Dispose();
    }
}
