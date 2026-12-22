using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Gerris.Desktop.Shell;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>The bottom panel's tab strip: a tool adds its tab, and the selection shows that tab's content.</summary>
[TestClass]
[TestCategory("UI")]
public sealed class BottomTabsTests
{
    [TestMethod]
    public void AddTab_NewTab_IsSelectedAndItsContentIsShown()
    {
        UiSession.Run(() =>
        {
            var tabs = new BottomTabs();
            using var host = new ShownHost(tabs);
            var content = new Border();

            tabs.AddTab("first", "FIRST", content);

            Assert.AreEqual("first", tabs.SelectedId);
            Assert.AreSame(content, tabs.SelectedContent);
            Assert.IsTrue(tabs.GetVisualDescendants().Contains(content));
        });
    }

    [TestMethod]
    public void AddTab_SameIdAgain_SelectsTheExistingTabAndKeepsItsContent()
    {
        UiSession.Run(() =>
        {
            var tabs = new BottomTabs();
            using var host = new ShownHost(tabs);
            var original = new Border();
            var other = new Border();
            tabs.AddTab("first", "FIRST", original);
            tabs.AddTab("second", "SECOND", new Border());

            tabs.AddTab("first", "FIRST", other);

            Assert.AreEqual("first", tabs.SelectedId);
            Assert.AreSame(original, tabs.SelectedContent);
            Assert.IsFalse(tabs.GetVisualDescendants().Contains(other));
        });
    }

    [TestMethod]
    public void TabButton_Click_ShowsThatTabsContent()
    {
        UiSession.Run(() =>
        {
            var tabs = new BottomTabs();
            using var host = new ShownHost(tabs);
            var first = new Border();
            var second = new Border();
            tabs.AddTab("first", "FIRST", first);
            tabs.AddTab("second", "SECOND", second);

            var strip = tabs.GetVisualDescendants().OfType<TabStrip>().Single();
            strip.SelectedItem = strip.Items.OfType<TabStripItem>().Single(item => item.Name == "BottomTab-first");

            Assert.AreEqual("first", tabs.SelectedId);
            Assert.AreSame(first, tabs.SelectedContent);
            Assert.IsTrue(tabs.GetVisualDescendants().Contains(first));
            Assert.IsFalse(tabs.GetVisualDescendants().Contains(second));
        });
    }

    /// <summary>Shows the control in a window for the test, and closes the window when disposed.</summary>
    private sealed class ShownHost : IDisposable
    {
        private readonly Window _window;

        public ShownHost(Control content)
        {
            _window = new Window { Content = content };
            _window.Show();
        }

        public void Dispose() => _window.Close();
    }
}
