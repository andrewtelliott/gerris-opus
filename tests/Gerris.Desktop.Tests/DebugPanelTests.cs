using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>The DEBUG panel without a session: one sentence says how to start, and no columns or empty boxes show.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class DebugPanelTests
{
    [TestMethod]
    public void NoSession_ShowsOneStartSentenceAndHidesTheColumns()
    {
        UiSession.RunAsync(() =>
        {
            var app = (App)Application.Current!;
            using var appEngine = app.Engine;
            var shell = ShellTesting.Launch(app);
            shell.BottomPanel.Select("debug");
            ShellTesting.Settle(shell);

            var sentence = shell.GetVisualDescendants().OfType<TextBlock>().First(text => text.Name == "DebugEmpty");
            var heading = shell.GetVisualDescendants().OfType<TextBlock>().First(text => text.Text == "Call stack");

            Assert.IsTrue(sentence.IsEffectivelyVisible, "the sentence is shown without a session");
            Assert.IsTrue(sentence.Text!.StartsWith("No debug session yet", StringComparison.Ordinal));
            Assert.IsFalse(heading.IsEffectivelyVisible, "the column headings are hidden without a session");
            return Task.CompletedTask;
        });
    }
}
