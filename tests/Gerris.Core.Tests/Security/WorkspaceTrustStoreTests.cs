using System.Runtime.Versioning;
using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.TestKit;

namespace Gerris.Core.Tests.Security;

/// <summary>G-287: workspace trust grants persisted outside the workspace, keyed by canonical root.</summary>
[TestClass]
public sealed class WorkspaceTrustStoreTests
{
    private const string StoreName = "trust.json";

    [TestMethod]
    public void IsTrusted_NewRoot_IsFalse()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);

        Assert.IsFalse(new WorkspaceTrustStore(stores.PathOf(StoreName)).IsTrusted(root));
    }

    [TestMethod]
    public void Grant_ThenFreshInstance_IsTrusted()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = stores.PathOf(StoreName);

        Assert.IsTrue(new WorkspaceTrustStore(path).Grant(root).IsSuccess);

        Assert.IsTrue(new WorkspaceTrustStore(path).IsTrusted(root));
    }

    [TestMethod]
    public void Revoke_AfterGrant_StopsTrustForEveryInstance()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = stores.PathOf(StoreName);
        var granting = new WorkspaceTrustStore(path);
        var observer = new WorkspaceTrustStore(path);
        Assert.IsTrue(granting.Grant(root).IsSuccess);
        Assert.IsTrue(observer.IsTrusted(root));

        Assert.IsTrue(granting.Revoke(root).IsSuccess);

        Assert.IsFalse(granting.IsTrusted(root));
        Assert.IsFalse(observer.IsTrusted(root));
        Assert.IsFalse(new WorkspaceTrustStore(path).IsTrusted(root));
    }

    [TestMethod]
    public void IsTrusted_TrustedParent_DoesNotTrustChildOrSiblingPrefix()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var parent = workspace.CreateDirectory("proj");
        var child = workspace.CreateDirectory("proj/sub");
        var sibling = workspace.CreateDirectory("proj2");
        var store = new WorkspaceTrustStore(stores.PathOf(StoreName));
        Assert.IsTrue(store.Grant(OpenRoot(parent)).IsSuccess);

        Assert.IsTrue(store.IsTrusted(OpenRoot(parent)));
        Assert.IsFalse(store.IsTrusted(OpenRoot(child)));
        Assert.IsFalse(store.IsTrusted(OpenRoot(sibling)));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Grant_ThroughSymbolicLink_TrustsTheCanonicalRoot()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var real = workspace.CreateDirectory("real");
        var link = workspace.PathOf("link");
        File.CreateSymbolicLink(link, real);
        var store = new WorkspaceTrustStore(stores.PathOf(StoreName));

        Assert.IsTrue(store.Grant(OpenRoot(link)).IsSuccess);

        Assert.IsTrue(store.IsTrusted(OpenRoot(real)));
        Assert.IsTrue(store.IsTrusted(OpenRoot(link)));
    }

    [TestMethod]
    public void Grant_LockFileHeldByAnotherProcess_FailsWithTimeoutAndWritesNothing()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = stores.PathOf(StoreName);
        using var holder = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var store = new WorkspaceTrustStore(path);

        var result = store.Grant(root);

        Assert.AreEqual(ErrorCodes.Timeout, result.Error!.Code);
        Assert.IsFalse(File.Exists(path));
        Assert.IsFalse(store.IsTrusted(root));
    }

    [TestMethod]
    public void Grant_LockReleasedAfterBusy_Succeeds()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = stores.PathOf(StoreName);
        var store = new WorkspaceTrustStore(path);
        var holder = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        Assert.AreEqual(ErrorCodes.Timeout, store.Grant(root).Error!.Code);

        holder.Dispose();

        Assert.IsTrue(store.Grant(root).IsSuccess);
        Assert.IsTrue(store.IsTrusted(root));
    }

    [TestMethod]
    public void Grant_StoreInsideTheWorkspace_IsRefusedAndWritesNothing()
    {
        using var workspace = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = workspace.PathOf(".gerris/" + StoreName);
        var store = new WorkspaceTrustStore(path);

        var result = store.Grant(root);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.IsFalse(File.Exists(path));
        Assert.IsFalse(store.IsTrusted(root));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Grant_StoreLinkedIntoTheWorkspace_IsRefused()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var target = workspace.PathOf(StoreName);
        var link = stores.PathOf(StoreName);
        File.CreateSymbolicLink(link, target);
        var store = new WorkspaceTrustStore(link);

        var result = store.Grant(root);

        Assert.AreEqual(ErrorCodes.InvalidArgument, result.Error!.Code);
        Assert.IsFalse(File.Exists(target));
    }

    [TestMethod]
    public void IsTrusted_ForgedGrantInsideTheWorkspace_IsIgnored()
    {
        using var workspace = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = workspace.WriteText(".gerris/" + StoreName, Forged(root, 1));

        Assert.IsFalse(new WorkspaceTrustStore(path).IsTrusted(root));
    }

    [TestMethod]
    [DataRow("{not json", DisplayName = "not JSON")]
    [DataRow("[]", DisplayName = "not an object")]
    [DataRow("{\"version\":1,\"roots\":[1]}", DisplayName = "non-string grant")]
    [DataRow("{\"version\":1}", DisplayName = "missing grant list")]
    [DataRow("", DisplayName = "empty")]
    public void IsTrusted_CorruptStore_IsUntrusted(string content)
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = stores.WriteText(StoreName, content);

        Assert.IsFalse(new WorkspaceTrustStore(path).IsTrusted(root));
    }

    [TestMethod]
    public void IsTrusted_StoreWithUnknownVersion_IsUntrusted()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var path = stores.WriteText(StoreName, Forged(root, 2));

        Assert.IsFalse(new WorkspaceTrustStore(path).IsTrusted(root));
    }

    [TestMethod]
    public void Grant_OverCorruptStore_ReplacesItAndTrusts()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var store = new WorkspaceTrustStore(stores.WriteText(StoreName, "{not json"));

        Assert.IsTrue(store.Grant(root).IsSuccess);

        Assert.IsTrue(new WorkspaceTrustStore(store.FilePath).IsTrusted(root));
    }

    [TestMethod]
    public void IsTrusted_StoreIsADirectory_IsUntrustedAndGrantFails()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var root = OpenRoot(workspace.Root);
        var store = new WorkspaceTrustStore(stores.CreateDirectory(StoreName));

        Assert.IsFalse(store.IsTrusted(root));

        var result = store.Grant(root);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        Assert.IsFalse(store.IsTrusted(root));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.OSX | OperatingSystems.Linux)]
    [UnsupportedOSPlatform("windows")]
    public void Grant_OnSave_FileIsOwnerReadWriteOnly()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var store = new WorkspaceTrustStore(stores.PathOf(StoreName));

        Assert.IsTrue(store.Grant(OpenRoot(workspace.Root)).IsSuccess);

        Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.FilePath));
    }

    [TestMethod]
    public async Task Grant_TwoInstancesOnOneFileConcurrently_KeepsEveryGrant()
    {
        using var workspace = TempWorkspace.Create();
        using var stores = TempWorkspace.Create();
        var path = stores.PathOf(StoreName);
        var roots = Enumerable.Range(0, 24).Select(i => OpenRoot(workspace.CreateDirectory($"w{i}"))).ToArray();
        var first = new WorkspaceTrustStore(path);
        var second = new WorkspaceTrustStore(path);

        var tasks = roots.Select((root, i) => Task.Run(() => (i % 2 == 0 ? first : second).Grant(root)));
        var results = await Task.WhenAll(tasks);

        Assert.IsTrue(results.All(result => result.IsSuccess));
        var reader = new WorkspaceTrustStore(path);
        Assert.IsTrue(roots.All(reader.IsTrusted));
    }

    private static WorkspaceRoot OpenRoot(string directory) => WorkspaceRoot.Open(directory).Value;

    private static string Forged(WorkspaceRoot root, int version) =>
        $$"""{"version":{{version}},"roots":["{{root.Path.Value}}"]}""";
}
