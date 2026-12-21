using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Gerris.Core.Commands;
using Gerris.Core.Results;
using Gerris.Desktop.Commands;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Tests;

/// <summary>G-087: the palette opens from the platform's command shortcut, filters, runs a command, shows its failure and returns focus.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class CommandPaletteTests
{
    private const string FailingCommand = "gerris.test.fail";

    [TestMethod]
    public void CommandShortcut_OpensPaletteWithFilterFocusedAndEveryCommandListed()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);

            Press(shell, Key.P, PaletteModifiers(app));
            ShellTesting.Settle(shell);

            Assert.IsTrue(shell.Palette.IsOpen);
            Assert.IsTrue(shell.Palette.Input.IsFocused, "typing goes to the filter");
            Assert.AreEqual(engine.Commands.List().Count, shell.Palette.Results.Items.Count);
            Assert.AreEqual(0, shell.Palette.Results.SelectedIndex);
        });
    }

    [TestMethod]
    public void TypedFilter_RunsTheSelectedCommand_ThenClosesAndReturnsFocusToEditor()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);
            Assert.IsTrue(shell.ExplorerPane.IsEffectivelyVisible);

            Press(shell, Key.P, PaletteModifiers(app));
            shell.KeyTextInput("explorer");
            ShellTesting.Settle(shell);
            Assert.AreEqual(1, shell.Palette.Results.Items.Count, "only the explorer toggle matches");

            Press(shell, Key.Enter, RawInputModifiers.None);
            ShellTesting.Settle(shell);

            Assert.IsFalse(shell.ExplorerPane.IsEffectivelyVisible);
            Assert.IsFalse(shell.Palette.IsOpen);
            Assert.IsTrue(shell.Editor.TextArea.IsFocused);
        });
    }

    [TestMethod]
    public void ClickOnFilteredRow_RunsThatCommand_ThenClosesAndReturnsFocusToEditor()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);

            Press(shell, Key.P, PaletteModifiers(app));
            shell.KeyTextInput("explorer");
            ShellTesting.Settle(shell);
            ShellTesting.Click(shell, (Control)shell.Palette.Results.Items[0]!);

            Assert.IsFalse(shell.ExplorerPane.IsEffectivelyVisible);
            Assert.IsFalse(shell.Palette.IsOpen);
            Assert.IsTrue(shell.Editor.TextArea.IsFocused);
        });
    }

    [TestMethod]
    public void ClickOnFailingRow_ShowsItsErrorAndKeepsPaletteOpen()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            engine.Commands.Register(new CommandDescriptor(FailingCommand, "Always Fails", "Test", ["Read"]),
                (_, _, _) => ValueTask.FromResult(OperationResult<JsonElement?>.Failure(new OperationError(ErrorCodes.Conflict, "the thing is busy"))));
            var shell = ShellTesting.Launch(app);

            Press(shell, Key.P, PaletteModifiers(app));
            shell.KeyTextInput("always fails");
            ShellTesting.Settle(shell);
            ShellTesting.Click(shell, (Control)shell.Palette.Results.Items[0]!);

            Assert.IsTrue(shell.Palette.IsOpen);
            Assert.AreEqual("the thing is busy", shell.Palette.Error.Text);
        });
    }

    [TestMethod]
    public void FailedCommand_ShowsItsErrorAndKeepsPaletteOpen()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            engine.Commands.Register(new CommandDescriptor(FailingCommand, "Always Fails", "Test", ["Read"]),
                (_, _, _) => ValueTask.FromResult(OperationResult<JsonElement?>.Failure(new OperationError(ErrorCodes.Conflict, "the thing is busy"))));
            var shell = ShellTesting.Launch(app);

            Press(shell, Key.P, PaletteModifiers(app));
            shell.KeyTextInput("always fails");
            ShellTesting.Settle(shell);
            Press(shell, Key.Enter, RawInputModifiers.None);
            ShellTesting.Settle(shell);

            Assert.IsTrue(shell.Palette.IsOpen);
            Assert.IsTrue(shell.Palette.Error.IsVisible);
            Assert.AreEqual("the thing is busy", shell.Palette.Error.Text);
        });
    }

    [TestMethod]
    public void Escape_ClosesPaletteAndReturnsFocusToEditor()
    {
        UiSession.Run(() =>
        {
            var app = (App)Application.Current!;
            using var engine = app.Engine;
            var shell = ShellTesting.Launch(app);

            Press(shell, Key.P, PaletteModifiers(app));
            Press(shell, Key.Escape, RawInputModifiers.None);
            ShellTesting.Settle(shell);

            Assert.IsFalse(shell.Palette.IsOpen);
            Assert.IsTrue(shell.Editor.TextArea.IsFocused);
        });
    }

    /// <summary>The platform's command key with Shift, as the palette's shortcut is bound.</summary>
    private static RawInputModifiers PaletteModifiers(App app) =>
        (RawInputModifiers)(int)(app.PlatformSettings!.HotkeyConfiguration.CommandModifiers | KeyModifiers.Shift);

    private static void Press(ShellWindow shell, Key key, RawInputModifiers modifiers)
    {
        shell.KeyPress(key, modifiers, PhysicalKey.None, null);
        shell.KeyRelease(key, modifiers, PhysicalKey.None, null);
    }
}
