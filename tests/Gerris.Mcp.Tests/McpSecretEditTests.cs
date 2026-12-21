using System.Text;
using System.Text.Json;
using Gerris.Core.Security;
using Gerris.Engine;
using Gerris.TestKit;
using ModelContextProtocol.Protocol;

namespace Gerris.Mcp.Tests;

/// <summary>
/// End to end: a document holding a secret is read masked, edited after the secret using offsets from that masked
/// text, saved, and the bytes on disk must hold the edit at the right place with the secret intact.
/// </summary>
[TestClass]
public sealed class McpSecretEditTests
{
    private const string Secret = "tok-7f3c9a1e52";

    [TestMethod]
    public async Task ReadEditSave_DocumentHoldsSecret_DiskHasEditAndSecretIntact()
    {
        using var temp = TempWorkspace.Create();
        const string original = "key=tok-7f3c9a1e52\nname=old\n";
        const string expected = "key=tok-7f3c9a1e52\nname=new\n";
        File.WriteAllBytes(Path.Combine(temp.Root, "doc.txt"), Encoding.UTF8.GetBytes(original));
        using var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless));
        Assert.IsTrue(engine.Workspaces.Open(temp.Root).IsSuccess);
        var session = new McpSession(engine, new McpSessionOptions(temp.Root, McpProfile.Full));
        var workspaceId = session.GetWorkspace().Value.WorkspaceId;
        var registry = McpToolTable.CreateRegistry(new SecretRedactor([Secret]));

        var read = await registry.Call(session, "read_document", Args($$"""{"workspaceId":"{{workspaceId}}","path":"doc.txt"}"""), CancellationToken.None);
        var masked = read.StructuredContent!.Value.GetProperty("text").GetString()!;
        var version = read.StructuredContent!.Value.GetProperty("version").GetInt64();
        Assert.DoesNotContain(Secret, masked);

        // The mask keeps every offset, so an edit computed from the masked text lands on the real document.
        var offset = masked.IndexOf("old", StringComparison.Ordinal);
        var edit = await registry.Call(session, "apply_edits", Args($$"""{"workspaceId":"{{workspaceId}}","path":"doc.txt","expectedVersion":{{version}},"edits":[{"offset":{{offset}},"length":3,"text":"new"}]}"""), CancellationToken.None);
        Assert.IsFalse(edit.IsError ?? false);

        var save = await registry.Call(session, "save_document", Args($$"""{"workspaceId":"{{workspaceId}}","path":"doc.txt"}"""), CancellationToken.None);
        Assert.IsFalse(save.IsError ?? false);

        CollectionAssert.AreEqual(Encoding.UTF8.GetBytes(expected), File.ReadAllBytes(Path.Combine(temp.Root, "doc.txt")));
    }

    private static IDictionary<string, JsonElement> Args(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
    }
}
