using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Desktop.Debugging;
using Gerris.Engine;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>The watch and console panel: watches re-evaluate on each stop; evaluation needs a trusted folder; output stays bounded.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class WatchConsolePanelTests
{
    private const string DeniedMessage = "Evaluating an expression can run code in the debuggee, which needs execution permission.";

    [TestMethod]
    public void UntrustedWorkspace_RefusesEvaluationAndOffersTrust()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            using var temp = TempWorkspace.Create();
            engine.Workspaces.Open(temp.Root, watch: false);
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var panel = new WatchConsolePanel(engine, selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);

            Assert.IsFalse(engine.IsTrusted(engine.Workspaces.Current!.Root));
            ((TextBox)Find(panel, "WatchInput")).Text = "x";
            ((TextBox)Find(panel, "WatchInput")).RaiseEvent(Enter());
            ShellTesting.Settle(shell);
            Assert.IsTrue(Find(panel, "WatchTrust").IsVisible, "the trust button is offered");

            ((TextBox)Find(panel, "ConsoleInput")).Text = "x";
            ((TextBox)Find(panel, "ConsoleInput")).RaiseEvent(Enter());
            ShellTesting.Settle(shell);
            Assert.AreEqual(DeniedMessage, Status(panel).Text, "console evaluation is refused the same way");
        });
    }

    [TestMethod]
    public void TrustedStop_ReevaluatesWatchAndShowsTheNewValue()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var appEngine = app.Engine;
            using var temp = TempWorkspace.Create();
            using var data = TempWorkspace.Create();
            using var engine = OpenTrusted(temp, data);
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var panel = new WatchConsolePanel(engine, selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);

            ((TextBox)Find(panel, "WatchInput")).Text = "x";
            ((TextBox)Find(panel, "WatchInput")).RaiseEvent(Enter());
            var first = await adapter.ReceiveAsync("evaluate");
            await adapter.RespondAsync(first, """{"result":"1","variablesReference":0}""");
            await UiSession.WaitUntilAsync(shell, () => Listed(panel).Contains("x = 1"));
            Assert.IsTrue(Listed(panel).Contains("x = 1"));

            var resuming = session.ContinueAsync(threadId: 1);
            await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), """{"allThreadsContinued":true}""");
            await resuming.WaitAsync(TimeSpan.FromSeconds(30));
            await adapter.StopAsync(session);
            ShellTesting.Settle(shell);

            var again = await adapter.ReceiveAsync("evaluate");
            await adapter.RespondAsync(again, """{"result":"2","variablesReference":0}""");
            await UiSession.WaitUntilAsync(shell, () => Listed(panel).Contains("x = 2"));
            Assert.IsTrue(Listed(panel).Contains("x = 2"), "the watch shows its value at the new stop");
        });
    }

    [TestMethod]
    public void FailingWatch_ShowsItsErrorAndLeavesTheOthersEvaluated()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var appEngine = app.Engine;
            using var temp = TempWorkspace.Create();
            using var data = TempWorkspace.Create();
            using var engine = OpenTrusted(temp, data);
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var panel = new WatchConsolePanel(engine, selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);

            await AddWatch(adapter, shell, panel, "ok", "1");
            ((TextBox)Find(panel, "WatchInput")).Text = "bad";
            ((TextBox)Find(panel, "WatchInput")).RaiseEvent(Enter());
            for (var i = 0; i < 2; i++)
            {
                var request = await adapter.ReceiveAsync("evaluate");
                if (request.Arguments.GetProperty("expression").GetString() == "bad")
                {
                    await adapter.FailAsync(request, "no such name");
                }
                else
                {
                    await adapter.RespondAsync(request, """{"result":"1","variablesReference":0}""");
                }
            }
            await UiSession.WaitUntilAsync(shell, () => Listed(panel).Any(r => r.StartsWith("bad: ", StringComparison.Ordinal)));

            var rows = Listed(panel);
            Assert.IsTrue(rows.Contains("ok = 1"), "the healthy watch still evaluates");
            Assert.IsTrue(rows.Any(r => r.StartsWith("bad: ", StringComparison.Ordinal)), "the failing watch shows its error");
        });
    }

    [TestMethod]
    public void OutputFlood_StaysBoundedAndInOrder()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var panel = new WatchConsolePanel(engine, selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);

            var payload = new string('x', 200);
            for (var i = 0; i < 1000; i++)
            {
                session.Output.Append(DebugOutputCategory.Console, $"{i:D4}|{payload}\n");
            }
            for (var page = 0; page < 6; page++)
            {
                selection.Refresh();
                ShellTesting.Settle(shell);
            }

            var text = ((TextBox)Find(panel, "ConsoleOutput")).Text ?? string.Empty;
            Assert.IsTrue(text.Length <= WatchConsolePanel.ConsoleMaxChars, "the console is bounded");
            var indices = Regex.Matches(text, @"(?m)^(\d{4})\|").Select(m => int.Parse(m.Groups[1].Value)).ToList();
            Assert.IsTrue(indices.Count > 0);
            Assert.AreEqual(999, indices[^1], "the newest line is kept");
            Assert.IsTrue(indices.Zip(indices.Skip(1)).All(p => p.Second == p.First + 1), "the surviving lines are in order");
        });
    }

    private static async Task AddWatch(FakeDebugAdapter adapter, ShellWindow shell, Control panel, string expression, string result)
    {
        ((TextBox)Find(panel, "WatchInput")).Text = expression;
        ((TextBox)Find(panel, "WatchInput")).RaiseEvent(Enter());
        var request = await adapter.ReceiveAsync("evaluate");
        await adapter.RespondAsync(request, $"{{\"result\":\"{result}\",\"variablesReference\":0}}");
        ShellTesting.Settle(shell);
    }

    /// <summary>
    /// An engine that persists trust under <paramref name="data"/> with <paramref name="workspace"/> open and trusted.
    /// The app's engine has no trust store, so trusted tests need their own.
    /// </summary>
    private static GerrisEngine OpenTrusted(TempWorkspace workspace, TempWorkspace data)
    {
        var engine = GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: data.Root));
        engine.Workspaces.Open(workspace.Root, watch: false);
        Assert.IsNull(engine.Trust!.Grant(engine.Workspaces.Current!.Root).Error);
        return engine;
    }

    private static KeyEventArgs Enter() => new() { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter };

    private static Control Find(Control root, string name) =>
        root.GetLogicalDescendants().OfType<Control>().Single(c => c.Name == name);

    private static List<string> Listed(Control root) =>
        ((ListBox)Find(root, "WatchList")).ItemsSource?.Cast<string>().ToList() ?? [];

    private static TextBlock Status(Control root) => (TextBlock)Find(root, "WatchStatus");
}
