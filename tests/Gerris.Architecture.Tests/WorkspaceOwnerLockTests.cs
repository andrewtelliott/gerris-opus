using System.Runtime.Versioning;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>G-286: one host at a time owns a workspace; the lock lives in the data folder, never in the workspace.</summary>
[TestClass]
public sealed class WorkspaceOwnerLockTests
{
    [TestMethod]
    public void Acquire_SecondHostForSameRoot_FailsWithConflictNamingFirstOwner()
    {
        using var temp = TempWorkspace.Create();
        var root = Root(temp, "proj");
        using var first = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), root, "desktop").Value;

        var second = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), root, "headless");

        Assert.IsFalse(second.IsSuccess);
        Assert.AreEqual(ErrorCodes.Conflict, second.Error!.Code);
        StringAssert.Contains(second.Error.Message, "already open in the desktop host");
        StringAssert.Contains(second.Error.Message, $"process {Environment.ProcessId}");
    }

    [TestMethod]
    public void Dispose_ReleasesRoot_NextHostCanAcquire()
    {
        using var temp = TempWorkspace.Create();
        var root = Root(temp, "proj");
        WorkspaceOwnerLock.Acquire(temp.PathOf("data"), root, "desktop").Value.Dispose();

        var next = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), root, "headless");

        Assert.IsTrue(next.IsSuccess);
        next.Value.Dispose();
    }

    [TestMethod]
    public void Acquire_DifferentRoots_BothSucceed()
    {
        using var temp = TempWorkspace.Create();
        using var first = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), Root(temp, "a"), "desktop").Value;

        var second = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), Root(temp, "b"), "headless");

        Assert.IsTrue(second.IsSuccess);
        second.Value.Dispose();
    }

    [TestMethod]
    public void Acquire_Lock_WritesOnlyUnderDataFolderNotWorkspace()
    {
        using var temp = TempWorkspace.Create();
        var root = Root(temp, "proj");
        using var held = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), root, "desktop").Value;

        Assert.IsEmpty(Directory.GetFileSystemEntries(root));
        Assert.IsNotEmpty(Directory.GetFiles(temp.PathOf("data"), "*", SearchOption.AllDirectories));
    }

    [TestMethod]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    public void Acquire_LocksFolderNotWritable_FailsWithPermissionDeniedNotConflict()
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            Assert.Inconclusive("Read-only directory modes are POSIX-only.");
        }

        using var temp = TempWorkspace.Create();
        var root = Root(temp, "proj");
        var locks = temp.PathOf(Path.Combine("data", "locks"));
        Directory.CreateDirectory(locks);
        File.SetUnixFileMode(locks, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = WorkspaceOwnerLock.Acquire(temp.PathOf("data"), root, "desktop");

            Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        }
        finally
        {
            File.SetUnixFileMode(locks, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static string Root(TempWorkspace temp, string name)
    {
        var path = temp.PathOf(name);
        Directory.CreateDirectory(path);
        return path;
    }
}
