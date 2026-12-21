using Gerris.Core.Paths;
using Gerris.Core.Results;
using Gerris.Core.Security;
using Gerris.Core.Workspaces;
using Gerris.Engine;
using Gerris.Languages.Definitions;
using Gerris.Languages.Lsp;
using Gerris.Languages.Providers;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// The engine's language-session registry: one session per root and language, refused for an untrusted root, closed when
/// its trust is revoked or its workspace closes. Sessions are looked up but never started, so no server process runs.
/// </summary>
[TestClass]
public sealed class LanguageSessionsTests
{
    [TestMethod]
    public async Task GetAsync_SameRootAndLanguage_ReturnsTheSameSession()
    {
        using var temp = TempWorkspace.Create();
        using var trustDir = TempWorkspace.Create();
        var trust = Trust(trustDir);
        Assert.IsTrue(trust.Grant(Root(temp)).IsSuccess);
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, trust);

        var first = await GetAsync(sessions, temp, "a.cs");
        var second = await GetAsync(sessions, temp, "b.cs");

        Assert.AreSame(first, second);
    }

    [TestMethod]
    public async Task GetAsync_UntrustedRoot_FailsWithPermissionDeniedAndNoSession()
    {
        using var temp = TempWorkspace.Create();
        using var trustDir = TempWorkspace.Create();
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, Trust(trustDir));

        var result = await sessions.GetAsync(Root(temp), File(temp, "a.cs"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.PermissionDenied, result.Error!.Code);
        Assert.AreEqual(LanguageSessions.WorkspaceUntrusted, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task GetAsync_LanguageWithoutServer_FailsWithProviderUnavailableAndNoServerReason()
    {
        using var temp = TempWorkspace.Create();
        using var trustDir = TempWorkspace.Create();
        var trust = Trust(trustDir);
        Assert.IsTrue(trust.Grant(Root(temp)).IsSuccess);
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, trust, withServer: false);

        var result = await sessions.GetAsync(Root(temp), File(temp, "a.cs"));

        Assert.IsFalse(result.IsSuccess);
        Assert.AreEqual(ErrorCodes.ProviderUnavailable, result.Error!.Code);
        Assert.AreEqual(LanguageSessions.NoServer, result.Error.Details!["reason"]);
    }

    [TestMethod]
    public async Task Revoke_TrustRevokedThenGrantedAgain_DropsTheSessionBeforeAnyLookup()
    {
        using var temp = TempWorkspace.Create();
        using var trustDir = TempWorkspace.Create();
        var trust = Trust(trustDir);
        Assert.IsTrue(trust.Grant(Root(temp)).IsSuccess);
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, trust);
        var before = await GetAsync(sessions, temp, "a.cs");

        // No lookup happens between the revoke and the grant: only the store's change event can close the session.
        Assert.IsTrue(trust.Revoke(Root(temp)).IsSuccess);
        Assert.IsTrue(trust.Grant(Root(temp)).IsSuccess);
        var after = await GetAsync(sessions, temp, "a.cs");

        Assert.AreNotSame(before, after);
    }

    [TestMethod]
    public async Task CloseWorkspaceAsync_AfterASession_NextLookupCreatesANewSession()
    {
        using var temp = TempWorkspace.Create();
        using var trustDir = TempWorkspace.Create();
        var trust = Trust(trustDir);
        Assert.IsTrue(trust.Grant(Root(temp)).IsSuccess);
        await using var host = new LanguageServerHost();
        await using var sessions = Sessions(host, trust);
        var before = await GetAsync(sessions, temp, "a.cs");

        await sessions.CloseWorkspaceAsync(Root(temp));
        var after = await GetAsync(sessions, temp, "a.cs");

        Assert.AreNotSame(before, after);
    }

    private static WorkspaceTrustStore Trust(TempWorkspace trustDir) => new(Path.Combine(trustDir.Root, "trust.json"));

    private static LanguageSessions Sessions(LanguageServerHost host, WorkspaceTrustStore trust, bool withServer = true)
    {
        var server = withServer ? new ProviderCommand(FakeProcess.ExecutablePath, ["sleep-forever"]) : null;
        var registry = LanguageRegistry.Create([new LanguageDefinition("csharp") { Extensions = [".cs"], LanguageServer = server, Origin = DefinitionOrigin.BuiltIn }]);
        return new LanguageSessions(registry, host, trust);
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
