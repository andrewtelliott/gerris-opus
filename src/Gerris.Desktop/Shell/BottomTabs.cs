using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Gerris.Desktop.Shell;

/// <summary>
/// The bottom panel: a strip of tabs, one per tool, above the selected tool's content. A tool shows itself with
/// <see cref="AddTab"/>. The other tabs' content is kept, not rebuilt, when the selection changes.
/// </summary>
internal sealed class BottomTabs : DockPanel
{
    private readonly StackPanel _strip = new() { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 4, 8, 0) };
    private readonly ContentControl _body = new();
    private readonly Dictionary<string, (Button Button, Control Content)> _tabs = [];

    public BottomTabs()
    {
        DockPanel.SetDock(_strip, Dock.Top);
        Children.Add(_strip);
        Children.Add(_body);
    }

    /// <summary>The id of the selected tab; null when there are no tabs.</summary>
    internal string? SelectedId { get; private set; }

    /// <summary>The content of the selected tab; null when there are no tabs.</summary>
    internal Control? SelectedContent => SelectedId is null ? null : _tabs[SelectedId].Content;

    /// <summary>
    /// Adds a tab showing <paramref name="content"/> and selects it. When <paramref name="id"/> already has a tab, that
    /// tab is only selected and <paramref name="content"/> is not used.
    /// </summary>
    public void AddTab(string id, string title, Control content)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(content);
        if (!_tabs.ContainsKey(id))
        {
            var button = new Button { Name = $"BottomTab-{id}", Content = title, FontSize = 11, Margin = new Thickness(0, 0, 4, 0) };
            button.Click += (_, _) => Select(id);
            _strip.Children.Add(button);
            _tabs.Add(id, (button, content));
        }

        Select(id);
    }

    /// <summary>Moves focus to the selected tab's button, so the next Tab goes on into that tab's content.</summary>
    internal bool FocusSelected() => SelectedId is { } id && _tabs[id].Button.Focus();

    internal void Select(string id)
    {
        SelectedId = id;
        foreach (var (tabId, (button, _)) in _tabs)
        {
            button.FontWeight = tabId == id ? FontWeight.SemiBold : FontWeight.Normal;
        }

        _body.Content = _tabs[id].Content;
    }
}
