using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// The engine's language-session registry: one session per root and language, refused for an untrusted root, closed with
/// its workspace (G-258 prerequisite). Sessions are looked up but never started, so no server process runs.
/// </summary>
[TestClass]
public sealed class LanguageSessionsTests
{
    [TestMethod]
    public async Task GetAsync_SameRootAndLanguage_ReturnsTheSameSession()
    {
        using var temp = TempWorkspace.Create();
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, _ => true);

        var first = await GetAsync(sessions, temp, "a.cs");
        var second = await GetAsync(sessions, temp, "b.cs");

        Assert.AreSame(first, second);
    }

    [TestMethod]
    public async Task GetAsync_UntrustedRoot_FailsWithPermissionDeniedAndNoSession()
    {
        using var temp = TempWorkspace.Create();
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, _ => false);

        var result = await sessions.GetAsync(Root(temp), File(temp, "a.cs"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        Assert.AreEqual(LanguageSessions.WorkspaceUntrusted, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task GetAsync_LanguageWithoutServer_FailsWithProviderUnavailableAndNoServerReason()
    {
        using var temp = TempWorkspace.Create();
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, _ => true, withServer: false);

        var result = await sessions.GetAsync(Root(temp), File(temp, "a.cs"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        Assert.AreEqual(LanguageSessions.NoServer, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task GetAsync_TrustRevokedAfterASession_ClosesTheRootsSessionAndRefusesIt()
    {
        using var temp = TempWorkspace.Create();
        await using var host = new LanguageServerHost();
        var trusted = true;
        await using var sessions = Sessions(host, _ => trusted);
        var before = await GetAsync(sessions, temp, "a.cs");

        trusted = false;
        var refused = await sessions.GetAsync(Root(temp), File(temp, "a.cs"));
        trusted = true;
        var after = await GetAsync(sessions, temp, "a.cs");

        Assert.AreEqual(ErrorCodes.PermissionDenied, refused.Error!.Code);
        Assert.AreNotSame(before, after, "the revoked root's session is closed, so the next trusted use starts a new one");
    }

    [TestMethod]
    public async Task CloseWorkspaceAsync_AfterASession_NextLookupCreatesANewSession()
    {
        using var temp = TempWorkspace.Create();
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, _ => true);
        var before = await GetAsync(sessions, temp, "a.cs");

        await sessions.CloseWorkspaceAsync(Root(temp));
        var after = await GetAsync(sessions, temp, "a.cs");

        Assert.AreNotSame(before, after);
    }

    private static LanguageSessions Sessions(LanguageServerHost host, Func<WorkspaceRoot, bool> isTrusted, bool withServer = true)
    {
        var server = withServer ? new ProviderCommand(FakeProcess.ExecutablePath, ["sleep-forever"]) : null;
        var registry = LanguageRegistry.Create([new LanguageDefinition("csharp") { Extensions = [".cs"], LanguageServer = server, Origin = DefinitionOrigin.BuiltIn }]);
        return new LanguageSessions(registry, host, isTrusted);
    }

    private static async Task<LanguageServerSession> GetAsync(LanguageSessions sessions, TempWorkspace temp, string file)
    {
        var result = await sessions.GetAsync(Root(temp), File(temp, file));
        Assert.IsTrue(result.IsSuccess, result.ToString());
        return result.Value!;
    }

    private static WorkspaceRoot Root(TempWorkspace temp) => WorkspaceRoot.Open(temp.Root).Value!;

    private static AbsolutePath File(TempWorkspace temp, string name) => AbsolutePath.FromOs(Path.Combine(temp.Root, name));
}
