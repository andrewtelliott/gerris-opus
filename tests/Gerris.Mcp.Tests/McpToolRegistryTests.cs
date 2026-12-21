using Gerris.Core.Results;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>G-236 and G-241: only catalog tools register, and a session's profile decides what it lists and may call.</summary>
[TestClass]
public sealed class McpToolRegistryTests
{
    [TestMethod]
    public void Create_SameToolRegisteredTwice_ThrowsArgumentException()
    {
        var rows = new[]
        {
            new McpToolRegistration("get_workspace", "{}", Unused),
            new McpToolRegistration("get_workspace", "{}", Unused),
        };

        Assert.ThrowsExactly<ArgumentException>(() => McpToolRegistry.Create(rows));
    }

    [TestMethod]
    public void Create_NameNotInCatalog_ThrowsArgumentException()
    {
        var rows = new[] { new McpToolRegistration("no_such_tool", "{}", Unused) };

        Assert.ThrowsExactly<ArgumentException>(() => McpToolRegistry.Create(rows));
    }

    [TestMethod]
    public void ListTools_ReadOnlyProfile_ListsOnlyReadTools()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));

        var names = McpToolTable.CreateRegistry().ListTools(session).Select(tool => tool.Name).ToArray();

        CollectionAssert.AreEqual(new[] { "get_workspace", "read_document" }, names);
    }

    [TestMethod]
    public void Call_ToolNotAllowedByProfile_ReturnsPermissionDeniedToolError()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.ReadOnly));

        var result = McpToolTable.CreateRegistry().Call(session, "apply_edits", null);

        Assert.IsTrue(result.IsError);
        Assert.IsTrue(((TextContentBlock)result.Content.Single()).Text.Contains(ErrorCodes.PermissionDenied, StringComparison.Ordinal));
    }

    [TestMethod]
    public void Call_UnregisteredName_ThrowsUnknownToolProtocolError()
    {
        using var temp = TempWorkspace.Create();
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));

        Assert.ThrowsExactly<McpProtocolException>(() =>
            McpToolTable.CreateRegistry().Call(session, "no_such_tool", null));
    }

    [TestMethod]
    [DataRow(McpProfile.ReadOnly, McpScopes.Read)]
    [DataRow(McpProfile.Programmer, McpScopes.Read | McpScopes.Edit | McpScopes.Execute)]
    [DataRow(McpProfile.Debug, McpScopes.Read | McpScopes.Debug | McpScopes.Execute)]
    [DataRow(McpProfile.Full, McpScopes.All)]
    public void ScopesOf_EachProfile_GrantsItsScopes(McpProfile profile, McpScopes expected)
    {
        Assert.AreEqual(expected, McpProfiles.ScopesOf(profile));
    }

    private static CallToolResult Unused(McpToolCall call) => throw new NotSupportedException();
}
