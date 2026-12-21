using Gerris.Core.Documents;
using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Mcp.Tests;

/// <summary>G-235: a session hands out workspace ids only for its authorized root and resolves only its own, current ids.</summary>
[TestClass]
public sealed class McpSessionTests
{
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
    public void Constructor_AuthorizedRootIsNotAWorkspaceRoot_ThrowsArgumentException()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));

        Assert.ThrowsExactly<ArgumentException>(() =>
            new McpSession(engine, new McpSessionOptions(temp.PathOf("missing"), McpProfile.Full)));
    }
}
