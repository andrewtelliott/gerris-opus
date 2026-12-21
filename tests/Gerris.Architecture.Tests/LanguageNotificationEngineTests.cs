using System.Text.Json;
using Gerris.Core.Documents;
using Gerris.Core.Paths;
using Gerris.Headless;
using Gerris.Languages.Lsp;
using Gerris.TestKit;

namespace Gerris.Architecture.Tests;

/// <summary>
/// G-284: the engine forwards document saves and workspace file events to a running language server. The server is the
/// FakeProcess <c>lsp-record</c> operation, which asks for save notifications with text and for <c>*.demo</c> watchers,
/// and logs what it receives; each test waits, bounded, for the notification to appear in that log.
/// </summary>
[TestClass]
public sealed class LanguageNotificationEngineTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Save_ServerAskedForText_ReceivesDidSaveWithTheSavedText()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        var log = temp.PathOf("server.log");
        UserLanguageEngineTests.WriteUserLanguage(temp, "lsp-record:" + log);
        using var engine = HeadlessHost.CreateEngine(temp.PathOf("data"));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var opened = workspace.Documents.Open("a.demo").Value;
        var path = opened.Location.Absolute;
        using var timeout = new CancellationTokenSource(Patience);
        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        var completion = await LanguageFeatures.CompleteAsync(session, opened.Document, path, 0, timeout.Token);
        Assert.IsTrue(completion.IsSuccess, completion.Error?.Message);
        Assert.IsTrue(opened.Document.ApplyEdits(opened.Document.Version, [TextEdit.Insert(0, "// ")]).IsSuccess);

        var saved = workspace.Documents.Save(opened.Id);

        Assert.IsTrue(saved.IsSuccess, saved.Error?.Message);
        using var didSave = JsonDocument.Parse(await AwaitRecordAsync(log, "textDocument/didSave", timeout.Token));
        Assert.AreEqual("// let x", didSave.RootElement.GetProperty("text").GetString());
    }

    [TestMethod]
    public async Task FilesChanged_ExternalWriteToDemoFile_ServerReceivesDidChangeWatchedFiles()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "let x");
        var log = temp.PathOf("server.log");
        UserLanguageEngineTests.WriteUserLanguage(temp, "lsp-record:" + log);
        using var engine = HeadlessHost.CreateEngine(temp.PathOf("data"));
        var workspace = engine.Workspaces.Open(temp.PathOf("proj")).Value;
        Assert.IsTrue(engine.Trust!.Grant(workspace.Root).IsSuccess);
        var opened = workspace.Documents.Open("a.demo").Value;
        var path = opened.Location.Absolute;
        using var timeout = new CancellationTokenSource(Patience);
        var session = (await engine.LanguageSessions.GetAsync(workspace.Root, path)).Value;
        var completion = await LanguageFeatures.CompleteAsync(session, opened.Document, path, 0, timeout.Token);
        Assert.IsTrue(completion.IsSuccess, completion.Error?.Message);

        temp.WriteText("proj/b.demo", "let y");

        using var changed = JsonDocument.Parse(await AwaitRecordAsync(log, "workspace/didChangeWatchedFiles", timeout.Token));
        var uris = changed.RootElement.GetProperty("changes").EnumerateArray().Select(change => change.GetProperty("uri").GetString()).ToList();
        Assert.IsTrue(uris.Any(uri => uri!.EndsWith("/proj/b.demo", StringComparison.Ordinal)), string.Join(", ", uris));
    }

    /// <summary>
    /// Waits until the recording server has logged <paramref name="method"/> and returns that notification's params as JSON.
    /// The loop ends by cancellation, so a notification that never arrives fails the test at the bound.
    /// </summary>
    private static async Task<string> AwaitRecordAsync(string log, string method, CancellationToken cancellationToken)
    {
        while (true)
        {
            if (File.Exists(log))
            {
                foreach (var line in File.ReadLines(log))
                {
                    if (line.StartsWith(method + "\t", StringComparison.Ordinal))
                    {
                        return line[(method.Length + 1)..];
                    }
                }
            }

            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken).ConfigureAwait(false);
        }
    }
}
