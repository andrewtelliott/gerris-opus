using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Desktop.Debugging;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>The call stack panel: selecting a frame opens its source and re-scopes the variables; a continue leaves no stale frame; long stacks page.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class CallStackPanelTests
{
    private const string NoSourceMessage = "This frame has no source file.";

    [TestMethod]
    public void SelectFrame_OpensSourceAtItsLineAndScopesVariablesToIt()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            using var temp = TempWorkspace.Create();
            var file = temp.WriteText("main.txt", "one\ntwo\nthree\nfour\n");
            engine.Workspaces.Open(temp.Root, watch: false);
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var stack = new CallStackPanel(selection, shell.Tabs, shell.Editor);
            _ = new VariablesPanel(selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(2, request => Answer(request, file));

            await UiSession.WaitUntilAsync(shell, () => ((ListBox)Find(stack, "CallStackFrames")).ItemCount > 0);
            ((ListBox)Find(stack, "CallStackFrames")).SelectedIndex = 0;
            ShellTesting.Settle(shell);
            var served = await adapter.ServeAsync(4, request => Answer(request, file));
            ShellTesting.Settle(shell);

            Assert.IsNotNull(shell.Tabs.Active, "the frame's source is opened");
            Assert.AreEqual(3, shell.Editor.TextArea.Caret.Line, "the caret sits on the frame's line");
            Assert.IsTrue(served.Any(r => r.Command == "scopes" && r.Arguments.GetProperty("frameId").GetInt32() == 1),
                "the variables are scoped to the selected frame");
        });
    }

    [TestMethod]
    public void Continue_LeavesNoFrameListed()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            using var temp = TempWorkspace.Create();
            var file = temp.WriteText("main.txt", "one\ntwo\nthree\nfour\n");
            engine.Workspaces.Open(temp.Root, watch: false);
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var stack = new CallStackPanel(selection, shell.Tabs, shell.Editor);
            _ = new VariablesPanel(selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(2, request => Answer(request, file));
            await UiSession.WaitUntilAsync(shell, () => ((ListBox)Find(stack, "CallStackFrames")).ItemCount > 0);
            ((ListBox)Find(stack, "CallStackFrames")).SelectedIndex = 0;
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(4, request => Answer(request, file));
            ShellTesting.Settle(shell);

            var resuming = session.ContinueAsync(threadId: 1);
            await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), """{"allThreadsContinued":true}""");
            await resuming.WaitAsync(TimeSpan.FromSeconds(30));
            ShellTesting.Settle(shell);

            Assert.HasCount(0, Listed(stack, "CallStackFrames"));
            Assert.AreEqual("The program is running.", Status(stack).Text);
        });
    }

    [TestMethod]
    public void SelectFrame_WithoutSource_ShowsStatusAndOpensNothing()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            using var temp = TempWorkspace.Create();
            engine.Workspaces.Open(temp.Root, watch: false);
            var shell = ShellTesting.Launch(app);
            var tabsBefore = shell.Tabs.Tabs.Count;
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var stack = new CallStackPanel(selection, shell.Tabs, shell.Editor);
            _ = new VariablesPanel(selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(2, request => Answer(request, null));
            await UiSession.WaitUntilAsync(shell, () => ((ListBox)Find(stack, "CallStackFrames")).ItemCount > 0);
            ((ListBox)Find(stack, "CallStackFrames")).SelectedIndex = 0;
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(4, request => Answer(request, null));
            ShellTesting.Settle(shell);

            Assert.AreEqual(NoSourceMessage, Status(stack).Text);
            Assert.AreEqual(tabsBefore, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void SelectFrame_OutsideTheWorkspace_ShowsTheRefusalAndOpensNothing()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            using var temp = TempWorkspace.Create();
            using var outside = TempWorkspace.Create();
            var outsideFile = outside.WriteText("elsewhere.txt", "x\n");
            engine.Workspaces.Open(temp.Root, watch: false);
            var shell = ShellTesting.Launch(app);
            var tabsBefore = shell.Tabs.Tabs.Count;
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var stack = new CallStackPanel(selection, shell.Tabs, shell.Editor);
            _ = new VariablesPanel(selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(2, request => Answer(request, outsideFile));
            await UiSession.WaitUntilAsync(shell, () => ((ListBox)Find(stack, "CallStackFrames")).ItemCount > 0);
            ((ListBox)Find(stack, "CallStackFrames")).SelectedIndex = 0;
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(4, request => Answer(request, outsideFile));
            ShellTesting.Settle(shell);

            Assert.IsFalse(string.IsNullOrEmpty(Status(stack).Text));
            Assert.AreNotEqual(NoSourceMessage, Status(stack).Text, "the frame has a source; it is refused, not missing");
            Assert.AreEqual(tabsBefore, shell.Tabs.Tabs.Count);
        });
    }

    [TestMethod]
    public void MoreFrames_LoadsTheNextPageAfterTheFirst()
    {
        UiSession.RunAsync(async () =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true,"supportsDelayedStackTraceLoading":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            var stack = new CallStackPanel(selection, shell.Tabs, shell.Editor);
            _ = new VariablesPanel(selection);
            selection.SetSession(session);
            ShellTesting.Settle(shell);
            await adapter.ServeAsync(2, request => Paged(request));
            var more = (Button)Find(stack, "CallStackMore");
            await UiSession.WaitUntilAsync(shell, () => more.IsVisible);
            Assert.IsTrue(more.IsVisible, "a stack longer than one page offers the next page");
            Assert.HasCount(CallStackPanel.FramePageSize, Listed(stack, "CallStackFrames"));

            more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var next = await adapter.ReceiveAsync("stackTrace");
            Assert.AreEqual(CallStackPanel.FramePageSize, next.Arguments.GetProperty("startFrame").GetInt32());
            Assert.AreEqual(CallStackPanel.FramePageSize, next.Arguments.GetProperty("levels").GetInt32());
            await adapter.RespondAsync(next, Page(CallStackPanel.FramePageSize, CallStackPanel.FramePageSize, 250));
            await UiSession.WaitUntilAsync(shell, () => Listed(stack, "CallStackFrames").Count() == 2 * CallStackPanel.FramePageSize);

            Assert.HasCount(2 * CallStackPanel.FramePageSize, Listed(stack, "CallStackFrames"));
        });
    }

    /// <summary>The adapter's answer for the stack and scope requests a stopped session makes; the frame's source is <paramref name="path"/>.</summary>
    private static string Answer(FakeRequest request, string? path) => request.Command switch
    {
        "threads" => """{"threads":[{"id":1,"name":"main"}]}""",
        "stackTrace" => Frames(path),
        "scopes" => """{"scopes":[{"name":"Locals","variablesReference":5,"expensive":false}]}""",
        "variables" => """{"variables":[{"name":"x","value":"1","type":"int","variablesReference":0}]}""",
        _ => throw new AssertFailedException($"Unexpected request: {request.Command}"),
    };

    /// <summary>Two frames: frame 1 at line 3 of <paramref name="path"/> (no source when null), frame 2 without a source.</summary>
    private static string Frames(string? path)
    {
        var source = path is null ? string.Empty : $",\"source\":{{\"path\":\"{path}\"}}";
        return $$"""{"stackFrames":[{"id":1,"name":"main","line":3,"column":1{{source}}},{"id":2,"name":"caller","line":1,"column":1}],"totalFrames":2}""";
    }

    /// <summary>A stack of 250 frames: the first request gets frames 0..99, the next gets 100..199.</summary>
    private static string Paged(FakeRequest request) => request.Command switch
    {
        "threads" => """{"threads":[{"id":1,"name":"main"}]}""",
        "stackTrace" => Page(0, CallStackPanel.FramePageSize, 250),
        _ => throw new AssertFailedException($"Unexpected request: {request.Command}"),
    };

    /// <summary><paramref name="count"/> frames numbered from <paramref name="start"/>, out of <paramref name="total"/>.</summary>
    private static string Page(int start, int count, int total) =>
        "{\"stackFrames\":[" + string.Join(",", Enumerable.Range(start, count).Select(i => $"{{\"id\":{i + 1},\"name\":\"f{i}\",\"line\":1,\"column\":1}}")) + $"],\"totalFrames\":{total}}}";

    private static Control Find(Control root, string name) =>
        root.GetLogicalDescendants().OfType<Control>().Single(c => c.Name == name);

    private static IEnumerable<object> Listed(Control root, string name) =>
        ((ListBox)Find(root, name)).ItemsSource is { } items ? items.Cast<object>() : Enumerable.Empty<object>();

    private static TextBlock Status(Control root) => (TextBlock)Find(root, "CallStackStatus");
}
