using System.Runtime.CompilerServices;
using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-235 and G-240: a session hands out workspace ids only for its authorized root, and closing it cancels its operations.</summary>
[TestClass]
public sealed class McpSessionTests
{
    [TestMethod]
    public async Task Close_RunningOperationOfSession_CancelsItAndForgetsIt()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        using var operations = new McpOperations(TimeProvider.System, TimeSpan.FromMinutes(1));
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancel = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var id = operations.Start(session.Owner, "test_tool", async ct =>
        {
            running.SetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                observedCancel.SetResult();
                throw;
            }

            return new CallToolResult();
        }).Value;
        await running.Task.WaitAsync(TimeSpan.FromSeconds(10));

        session.Close(operations);

        await observedCancel.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(operations.Poll(session.Owner, id).IsSuccess);
    }

    [TestMethod]
    public void GetWorkspace_AuthorizedRootOpen_ReturnsIdAndRoot()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));

        var result = session.GetWorkspace();

        Assert.IsTrue(result.IsSuccess);
        Assert.AreEqual(32, result.Value.WorkspaceId.Length);
        Assert.IsTrue(result.Value.WorkspaceId.All(char.IsAsciiHexDigitLower));
    }

    [TestMethod]
    public void GetWorkspace_CalledTwiceForSameWorkspace_ReturnsSameId()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));

        var first = session.GetWorkspace().Value.WorkspaceId;
        var second = session.GetWorkspace().Value.WorkspaceId;

        Assert.AreEqual(first, second);
    }

    [TestMethod]
    public void GetWorkspace_NoWorkspaceOpen_ReturnsInvalidState()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));

        var result = session.GetWorkspace();

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, result.Error.Code);
    }

    [TestMethod]
    public void GetWorkspace_OpenWorkspaceOutsideAuthorizedRoot_ReturnsPermissionDenied()
    {
        using var authorized = TempWorkspace.Create();
        using var other = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(other.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(authorized.Root, McpProfile.Full));

        var result = session.GetWorkspace();

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error.Code);
    }

    [TestMethod]
    public void Resolve_IdIssuedToAnotherSession_ReturnsNotFound()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var issuer = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var other = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var id = issuer.GetWorkspace().Value.WorkspaceId;

        var result = other.Resolve(id);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.NotFound, result.Error.Code);
    }

    [TestMethod]
    public void Resolve_WorkspaceClosedSinceIssue_ReturnsStaleWorkspace()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(temp.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var id = session.GetWorkspace().Value.WorkspaceId;
        engine.Workspaces.Close(DirtyClosePolicy.Discard);

        var result = session.Resolve(id);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.InvalidState, result.Error.Code);
        Assert.AreEqual("stale_workspace", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public void Resolve_WorkspaceClosedAndAnotherOpened_ReturnsStaleWorkspace()
    {
        using var first = TempWorkspace.Create();
        using var second = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        engine.Workspaces.Open(first.Root, watch: false);
        var session = new McpSession(engine, new McpSessionOptions(first.Root, McpProfile.Full));
        var id = session.GetWorkspace().Value.WorkspaceId;
        engine.Workspaces.Close(DirtyClosePolicy.Discard);
        engine.Workspaces.Open(second.Root, watch: false);

        var result = session.Resolve(id);

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual("stale_workspace", result.Error.Details!["reason"]);
    }

    [TestMethod]
    public void Resolve_ClosedWorkspace_IsCollectable()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var closed = OpenAndIssue(engine, session, temp.Root);
        engine.Workspaces.Close(DirtyClosePolicy.Discard);

        for (var attempt = 0; attempt < 3 && closed.IsAlive; attempt++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.IsFalse(closed.IsAlive);
    }

    [TestMethod]
    public void Constructor_AuthorizedRootIsNotAWorkspaceRoot_ThrowsArgumentException()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));

        Assert.ThrowsExactly<ArgumentException>(() =>
            new McpSession(engine, new McpSessionOptions(temp.PathOf("missing"), McpProfile.Full)));
    }

    // Kept out of the test method so no stack slot of the test holds the workspace while the GC runs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference OpenAndIssue(GerrisEngine engine, McpSession session, string root)
    {
        engine.Workspaces.Open(root, watch: false);
        var weak = new WeakReference(engine.Workspaces.Current);
        session.GetWorkspace();
        return weak;
    }
}
