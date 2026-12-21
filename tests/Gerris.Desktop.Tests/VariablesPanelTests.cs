using Avalonia.Controls;
using Avalonia.LogicalTree;
using Gerris.Debugging;
using Gerris.Desktop.Debugging;

namespace Gerris.Desktop.Tests;

/// <summary>The variables panel: editing a value goes through the session and is refused when the adapter cannot change variables.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class VariablesPanelTests
{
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

    /// <summary>A variable with children, as a row the panel would list.</summary>
    private static VariablesPanel.Row Variable()
    {
        var variable = new DebugVariable("count", "42", "int", new VariablesHandle(7, 0), null, null, null, null);
        return VariablesPanel.Row.VariableRow(variable, 0, new VariablesHandle(3, 0));
    }

    private static TextBox Editor(VariablesPanel panel) =>
        panel.GetLogicalDescendants().OfType<TextBox>().Single(t => t.Name == "VariableEditor");

    private static TextBlock Status(VariablesPanel panel) =>
        panel.GetLogicalDescendants().OfType<TextBlock>().Single(t => t.Name == "VariablesStatus");
}
