using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Gerris.Debugging;
using Gerris.Debugging.Tests;
using Gerris.Desktop.Debugging;

namespace Gerris.Desktop.Tests;

/// <summary>The variables panel: editing a value goes through the session, every panel on the selection shows the result, and large child sets page.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class VariablesPanelTests
{
    private const int LocalsReference = 5;

    [TestMethod]
    public void BeginEdit_AdapterWithoutSetVariable_ShowsRefusalAndKeepsEditorHidden()
    {
        UiSession.RunAsync(async () =>
        {
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            var selection = new DebugSelection();
            selection.SetSession(session);
            var panel = new VariablesPanel(selection);

            panel.BeginEdit(Variable());

            Assert.IsFalse(Editor(panel).IsVisible);
            Assert.AreEqual("This debug adapter cannot change variables.", Status(panel).Text);
        });
    }

    [TestMethod]
    public void BeginEdit_AdapterWithSetVariable_OpensEditorWithCurrentValue()
    {
        UiSession.RunAsync(async () =>
        {
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true,"supportsSetVariable":true}""");
            var selection = new DebugSelection();
            selection.SetSession(session);
            var panel = new VariablesPanel(selection);

            panel.BeginEdit(Variable());

            Assert.IsTrue(Editor(panel).IsVisible);
            Assert.AreEqual("42", Editor(panel).Text);
        });
    }

    [TestMethod]
    public void Commit_SendsSetVariableAndEveryPanelOnTheSelectionShowsTheNewValue()
    {
        UiSession.RunAsync(async () =>
        {
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true,"supportsSetVariable":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            selection.SetSession(session);
            var first = new VariablesPanel(selection);
            var second = new VariablesPanel(selection);
            // Panels share the session's cache, so how many requests a refresh needs depends on timing: answer all of them.
            var value = "6";
            var set = new TaskCompletionSource<FakeRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ = adapter.ServeAsync(int.MaxValue, request =>
            {
                if (request.Command == "setVariable")
                {
                    value = request.Arguments.GetProperty("value").GetString()!;
                    set.SetResult(request);
                }

                return Reply(request, value);
            });
            Assert.IsTrue(selection.SelectFrame(new StackFrameHandle(1, 0, session.StopGeneration)));
            await UiSession.WaitUntilAsync(() => Listed(first).Any(r => r.Name == "x") && Listed(second).Any(r => r.Name == "x"));

            first.BeginEdit(Listed(first).Single(r => r.Name == "x"));
            Editor(first).Text = "7";
            Editor(first).RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
            await UiSession.WaitUntilAsync(() => Listed(first).Any(r => r.Name == "x" && r.Value == "7") && Listed(second).Any(r => r.Name == "x" && r.Value == "7"));

            var sent = (await set.Task).Arguments;
            Assert.AreEqual(LocalsReference, sent.GetProperty("variablesReference").GetInt32());
            Assert.AreEqual("x", sent.GetProperty("name").GetString());
            Assert.AreEqual("7", sent.GetProperty("value").GetString());
            Assert.AreEqual("7", Listed(first).Single(r => r.Name == "x").Value);
            Assert.AreEqual("7", Listed(second).Single(r => r.Name == "x").Value);
        });
    }

    [TestMethod]
    public void ExpandLargeChildSet_LoadsOnePageAndPagesTheRest()
    {
        UiSession.RunAsync(async () =>
        {
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true,"supportsSetVariable":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            selection.SetSession(session);
            var panel = new VariablesPanel(selection);
            Assert.IsTrue(selection.SelectFrame(new StackFrameHandle(1, 0, session.StopGeneration)));
            UiSession.Pump();
            await adapter.ServeAsync(2, request => request.Command == "scopes"
                ? Reply(request, "")
                : """{"variables":[{"name":"list","value":"250 items","type":"list","variablesReference":9}]}""");
            await UiSession.WaitUntilAsync(() => Listed(panel).Any(r => r.Name == "list"));

            var expanding = panel.ToggleAsync(Listed(panel).Single(r => r.Name == "list"));
            var first = await adapter.ReceiveAsync("variables");
            Assert.AreEqual(9, first.Arguments.GetProperty("variablesReference").GetInt32());
            Assert.IsFalse(first.Arguments.TryGetProperty("start", out _), "DAP: omitted start means the first child");
            Assert.AreEqual(VariablesPanel.PageSize, first.Arguments.GetProperty("count").GetInt32());
            await adapter.RespondAsync(first, Children(0, VariablesPanel.PageSize));
            await expanding;
            await UiSession.WaitUntilAsync(() => Listed(panel).Count(r => r.Depth == 2 && !r.IsMore) == VariablesPanel.PageSize);
            Assert.HasCount(VariablesPanel.PageSize, Listed(panel).Where(r => r.Depth == 2 && !r.IsMore));
            var more = Listed(panel).Single(r => r.IsMore);

            var loading = panel.ToggleAsync(more);
            var second = await adapter.ReceiveAsync("variables");
            Assert.AreEqual(VariablesPanel.PageSize, second.Arguments.GetProperty("start").GetInt32());
            await adapter.RespondAsync(second, Children(VariablesPanel.PageSize, 50));
            await loading;

            Assert.HasCount(VariablesPanel.PageSize + 50, Listed(panel).Where(r => r.Depth == 2 && !r.IsMore));
            Assert.IsFalse(Listed(panel).Any(r => r.IsMore), "a short page ends the child set");
        });
    }

    [TestMethod]
    public void Continue_ClearsTheVariablesAndRefusesAnOldScopeRow()
    {
        UiSession.RunAsync(async () =>
        {
            var adapter = new FakeDebugAdapter();
            var session = DebugTestHarness.NewSession(adapter);
            await session.StartWithAsync(adapter, """{"supportsConfigurationDoneRequest":true}""");
            await adapter.StopAsync(session);
            var selection = new DebugSelection();
            selection.SetSession(session);
            var panel = new VariablesPanel(selection);
            Assert.IsTrue(selection.SelectFrame(new StackFrameHandle(1, 0, session.StopGeneration)));
            UiSession.Pump();
            await adapter.ServeAsync(2, request => Reply(request, "6"));
            await UiSession.WaitUntilAsync(() => Listed(panel).Any(r => r.IsScope));
            var oldScope = Listed(panel).Single(r => r.IsScope);

            var resuming = session.ContinueAsync(threadId: 1);
            await adapter.RespondAsync(await adapter.ReceiveAsync("continue"), """{"allThreadsContinued":true}""");
            await resuming.WaitAsync(TimeSpan.FromSeconds(30));
            UiSession.Pump();

            Assert.IsEmpty(Listed(panel));
            Assert.AreEqual("Select a stack frame to see its variables.", Status(panel).Text);

            await panel.ToggleAsync(oldScope);
            Assert.IsEmpty(Listed(panel), "an old frame's scope must not list variables");
            Assert.AreNotEqual("Select a stack frame to see its variables.", Status(panel).Text, "the refusal of the stale reference is reported");
        });
    }

    /// <summary>A variable with children, as a row the panel would list.</summary>
    private static VariablesPanel.Row Variable()
    {
        var variable = new DebugVariable("count", "42", "int", new VariablesHandle(7, 0), null, null, null, null);
        return VariablesPanel.Row.VariableRow(variable, 0, new VariablesHandle(3, 0));
    }

    /// <summary>The adapter's answer for one request: one scope holding <c>x</c> = <paramref name="value"/>.</summary>
    private static string Reply(FakeRequest request, string value) => request.Command switch
    {
        "scopes" => $$"""{"scopes":[{"name":"Locals","variablesReference":{{LocalsReference}},"expensive":false}]}""",
        "variables" => $$"""{"variables":[{"name":"x","value":"{{value}}","type":"int","variablesReference":0}]}""",
        "setVariable" => $$"""{"value":"{{value}}","variablesReference":0}""",
        _ => throw new AssertFailedException($"Unexpected request: {request.Command}"),
    };

    /// <summary>A <c>variables</c> body of <paramref name="count"/> leaf children numbered from <paramref name="from"/>.</summary>
    private static string Children(int from, int count) =>
        "{\"variables\":[" + string.Join(",", Enumerable.Range(from, count).Select(i => $"{{\"name\":\"c{i}\",\"value\":\"{i}\",\"variablesReference\":0}}")) + "]}";

    private static List<VariablesPanel.Row> Listed(VariablesPanel panel) =>
        panel.GetLogicalDescendants().OfType<ListBox>().Single(l => l.Name == "VariablesList").ItemsSource?.Cast<VariablesPanel.Row>().ToList() ?? [];

    private static TextBox Editor(VariablesPanel panel) =>
        panel.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Name == "VariableEditor");

    private static TextBlock Status(VariablesPanel panel) =>
        panel.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "VariablesStatus");
}
