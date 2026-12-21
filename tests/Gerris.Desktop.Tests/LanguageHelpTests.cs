using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Desktop.Languages;
using Gerris.Desktop.Shell;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// The shell's language help on the real path: a user language definition whose server is <see cref="FakeProcess"/> in
/// <c>lsp:</c> mode, opened through a <see cref="ShellWindow"/> over a desktop engine.
/// </summary>
[TestClass]
[TestCategory("UI")]
public sealed class LanguageHelpTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public void Typing_TrustedUserLanguageServer_EnterInsertsTheOfferedItem()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: true);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();
            Assert.IsTrue(shell.Editor.TextArea.IsFocused, "the editor must hold the keyboard focus for typing");

            shell.KeyTextInput("d");
            UiSession.Pump();
            await shell.Language.LastRequest.WaitAsync(Timeout);
            UiSession.Pump();

            Assert.IsTrue(shell.Language.Ui.Completion.IsOpen, "the server's item is offered");
            shell.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.None, null);
            Assert.AreEqual("demoItem", shell.Tabs.Active!.Document.Snapshot.GetText(), "Enter replaces the typed word with the item");
            shell.Close();
        });
    }

    [TestMethod]
    public void Typing_LanguageWithoutServer_ShowsNoPopupAndNoStatus()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: false);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();
            Assert.IsTrue(shell.Editor.TextArea.IsFocused, "the editor must hold the keyboard focus for typing");

            shell.KeyTextInput("d");
            UiSession.Pump();
            await shell.Language.LastRequest.WaitAsync(Timeout);
            UiSession.Pump();

            Assert.IsFalse(shell.Language.Ui.Completion.IsOpen);
            Assert.IsFalse(shell.Language.StatusLine.IsVisible);
            shell.Close();
        });
    }

    [TestMethod]
    public void Typing_UntrustedFolder_StatusLineSaysWhyThereIsNoHelp()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: true);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();
            Assert.IsTrue(shell.Editor.TextArea.IsFocused, "the editor must hold the keyboard focus for typing");

            shell.KeyTextInput("d");
            UiSession.Pump();
            await shell.Language.LastRequest.WaitAsync(Timeout);
            UiSession.Pump();

            Assert.IsFalse(shell.Language.Ui.Completion.IsOpen, "no server starts for an untrusted folder");
            Assert.IsTrue(shell.Language.StatusLine.IsVisible);
            Assert.AreEqual(LanguageHelp.UntrustedMessage, shell.Language.Message);
            Assert.AreEqual("Trust this folder", shell.Language.TrustButton.Content);
            shell.Close();
        });
    }

    [TestMethod]
    public void CtrlSpace_TrustedUserLanguageServer_OffersTheItemAtTheCaret()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: true);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();

            shell.KeyPress(Key.Space, RawInputModifiers.Control, PhysicalKey.None, null);
            UiSession.Pump();
            await shell.Language.LastRequest.WaitAsync(Timeout);
            UiSession.Pump();

            Assert.IsTrue(shell.Language.Ui.Completion.IsOpen, "Ctrl+Space asks the server for completion at the caret");
            shell.Close();
        });
    }

    [TestMethod]
    public void ProgrammaticOpen_UntrustedLanguage_ShowsStatusWithoutTyping()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: true);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsFalse(shell.Language.StatusLine.IsVisible);

            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            UiSession.Pump();

            Assert.IsTrue(shell.Language.StatusLine.IsVisible, "opening the file by program shows why there is no help");
            shell.Close();
        });
    }

    [TestMethod]
    public void TrustChanged_AfterShellCloses_LeavesItsStatusAlone()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: true);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            UiSession.Pump();
            Assert.IsTrue(shell.Language.StatusLine.IsVisible);
            shell.Close();
            UiSession.Pump();

            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            UiSession.Pump();

            Assert.IsTrue(shell.Language.StatusLine.IsVisible, "a closed shell is not refreshed by later trust changes");
        });
    }

    [TestMethod]
    public void Trust_GrantedForTheFolder_StatusLineHides()
    {
        using var temp = TempWorkspace.Create();
        temp.WriteText("proj/a.demo", "");
        WriteUserLanguage(temp, server: true);
        UiSession.RunAsync(async () =>
        {
            using var engine = Create(temp);
            var shell = new ShellWindow(engine, new FakeShellDialogs());
            shell.Show();
            UiSession.Pump();
            Assert.IsTrue(shell.Tabs.Open("a.demo").IsSuccess);
            shell.Editor.TextArea.Focus();
            Assert.IsTrue(shell.Editor.TextArea.IsFocused, "the editor must hold the keyboard focus for typing");
            shell.KeyTextInput("d");
            UiSession.Pump();
            await shell.Language.LastRequest.WaitAsync(Timeout);
            UiSession.Pump();
            Assert.IsTrue(shell.Language.StatusLine.IsVisible);

            Assert.IsTrue(engine.Trust!.Grant(engine.Workspaces.Current!.Root).IsSuccess);
            UiSession.Pump();

            Assert.IsFalse(shell.Language.StatusLine.IsVisible);
            shell.Close();
        });
    }

    /// <summary>A desktop engine whose workspace (<c>proj</c>) is open and whose data directory holds the user language.</summary>
    private static GerrisEngine Create(TempWorkspace temp)
    {
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: temp.PathOf("data")));
        Assert.IsTrue(engine.Workspaces.Open(temp.PathOf("proj"), watch: false).IsSuccess);
        return engine;
    }

    private static void WriteUserLanguage(TempWorkspace temp, bool server)
    {
        var serverJson = server
            ? $", \"languageServer\": {{ \"command\": {JsonSerializer.Serialize(FakeProcess.ExecutablePath)}, \"args\": [\"lsp:demoItem\"] }}"
            : string.Empty;
        temp.WriteText("data/languages/demo.json", $"{{ \"id\": \"demo\", \"name\": \"Demo\", \"extensions\": [\".demo\"]{serverJson} }}");
        temp.WriteText("data/languages/demo.tmLanguage.json", """{ "scopeName": "source.demo", "patterns": [] }""");
    }
}
