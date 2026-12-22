using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;

namespace Gerris.Desktop.Shell;

/// <summary>
/// The bottom panel: a Fluent tab strip, one tab per tool, above the selected tool's content. A tool shows itself with
/// <see cref="AddTab"/>. The other tabs' content is kept, not rebuilt, when the selection changes. A tool may also give
/// an accessory (for the terminal, its sessions and the new-session button) that sits at the strip's right end while
/// that tool is selected.
/// </summary>
internal sealed class BottomTabs : DockPanel
{
    private readonly TabStrip _strip = new()
    {
        ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel { Orientation = Orientation.Horizontal }),
    };
    private readonly ContentControl _accessory = new() { IsVisible = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    private readonly ContentControl _body = new();
    private readonly Dictionary<string, (TabStripItem Item, Control Content, Control? Accessory)> _tabs = [];

    public BottomTabs()
    {
        _strip.SelectionChanged += OnStripSelectionChanged;
        DockPanel.SetDock(_accessory, Dock.Right);
        var head = new DockPanel { Height = 34, Children = { _accessory, _strip } };
        DockPanel.SetDock(head, Dock.Top);
        Children.Add(head);
        Children.Add(_body);
    }

    /// <summary>The id of the selected tab; null when there are no tabs.</summary>
    internal string? SelectedId { get; private set; }

    /// <summary>The content of the selected tab; null when there are no tabs.</summary>
    internal Control? SelectedContent => SelectedId is null ? null : _tabs[SelectedId].Content;

    /// <summary>
    /// Adds a tab showing <paramref name="content"/> and selects it. When <paramref name="id"/> already has a tab, that
    /// tab is only selected and <paramref name="content"/> and <paramref name="accessory"/> are not used.
    /// </summary>
    public void AddTab(string id, string title, Control content, Control? accessory = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(content);
        if (!_tabs.ContainsKey(id))
        {
            // Registered before the strip is given the item: the strip selects its first item at once, and that selection looks the tab up.
            var item = new TabStripItem { Name = $"BottomTab-{id}", Tag = id, Content = title, FontSize = 11, MinHeight = 30 };
            _tabs.Add(id, (item, content, accessory));
            _strip.Items.Add(item);
        }

        Select(id);
    }

    /// <summary>Moves focus to the selected tab's header, so the next Tab goes on into that tab's content.</summary>
    internal bool FocusSelected() => SelectedId is { } id && _tabs[id].Item.Focus();

    internal void Select(string id)
    {
        SelectedId = id;
        var (item, content, accessory) = _tabs[id];
        if (!ReferenceEquals(_strip.SelectedItem, item))
        {
            _strip.SelectedItem = item;
        }

        _body.Content = content;
        _accessory.Content = accessory;
        _accessory.IsVisible = accessory is not null;
    }

    // A header click or arrow key in the strip selects its tab; Select's own write to the strip finds the tab already selected.
    private void OnStripSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_strip.SelectedItem is TabStripItem { Tag: string id } && id != SelectedId)
        {
            Select(id);
        }
    }
}
