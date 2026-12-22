using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core.Results;
using Gerris.Desktop.Editing;
using Gerris.Tools.Terminals;

namespace Gerris.Desktop.Terminals;

/// <summary>
/// The terminal region of the bottom panel: the selected session's screen, an empty-state prompt, and a status line.
/// <see cref="TabBar"/> holds one tab per session (select, close) and the new-session button; the bottom panel docks it
/// on the strip beside the TERMINAL tab. Starts no shell by itself; a shell starts only when the user asks for one.
/// </summary>
internal sealed class TerminalPanel : Grid
{
    private readonly Dispatcher _dispatcher = Dispatcher.UIThread;
    private readonly TerminalService _service;
    private readonly StackPanel _tabs = new() { Orientation = Orientation.Horizontal };
    private readonly TextBlock _status = new() { Name = "Status", Margin = new Thickness(12, 0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly Border _empty = new()
    {
        Name = "EmptyTerminal",
        Background = new SolidColorBrush(TerminalPalette.Background),
        Child = new TextBlock
        {
            Text = "No terminal. Press + to start a shell.",
            Foreground = new SolidColorBrush(TerminalPalette.Foreground),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };
    private TerminalSession? _shown;

    public TerminalPanel(TerminalService service, ITextClipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(service);
        ArgumentNullException.ThrowIfNull(clipboard);
        _service = service;
        Display = new TerminalCanvas(clipboard);
        Display.Rejected += message => _status.Text = message;

        var newButton = new Button { Name = "NewTerminal", Content = "+", Margin = new Thickness(4, 2) };
        AutomationProperties.SetName(newButton, "New terminal");
        newButton.Click += (_, _) => Report(_service.Create());
        DockPanel.SetDock(newButton, Dock.Right);
        TabBar = new DockPanel
        {
            Name = "TerminalTabs",
            Children =
            {
                newButton,
                new ScrollViewer
                {
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = _tabs,
                },
            },
        };

        // The screen keeps its dark palette in both themes; the theme's edge colour frames it rather than a bare slab.
        var screen = new Border
        {
            BorderThickness = new Thickness(1),
            BorderBrush = EdgeBrush(),
            Child = new Grid { Children = { Display, _empty } },
        };
        RowDefinitions = new RowDefinitions("*,26");
        Grid.SetRow(screen, 0);
        Grid.SetRow(_status, 1);
        Children.Add(screen);
        Children.Add(_status);
    }

    /// <summary>The theme's low-contrast foreground, used as the screen's edge; grey when the theme has no such brush.</summary>
    private static IBrush EdgeBrush() =>
        Application.Current is { } app && app.TryGetResource("SystemControlForegroundBaseLowBrush", null, out var brush) && brush is IBrush edge
            ? edge
            : Brushes.Gray;

    /// <summary>The screen of the selected session.</summary>
    internal TerminalCanvas Display { get; }

    /// <summary>The session tabs and the new-session button; the bottom panel shows them on the strip while the terminal is selected.</summary>
    internal Control TabBar { get; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _service.Changed += OnServiceChanged;
        Refresh();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _service.Changed -= OnServiceChanged;
    }

    /// <summary>Service changes can come from any thread; the tabs are rebuilt on the UI thread.</summary>
    private void OnServiceChanged()
    {
        if (_dispatcher.CheckAccess())
        {
            Refresh();
        }
        else
        {
            _dispatcher.Post(Refresh);
        }
    }

    private void Refresh()
    {
        var selected = _service.Selected;
        _tabs.Children.Clear();
        foreach (var info in _service.List())
        {
            _tabs.Children.Add(Tab(info));
        }

        var previous = _shown;
        _shown = selected;
        Display.Session = selected;
        _empty.IsVisible = selected is null;
        _status.Text = string.Empty;

        // Focus follows a new selection the user made (or created). It does not follow a repaint that leaves the
        // selection alone (an agent starting a shell), nor the fallback after the shown session was closed.
        if (selected is not null && !ReferenceEquals(selected, previous) && previous?.State != TerminalState.Closed)
        {
            Display.Focus();
        }
    }

    private Control Tab(TerminalInfo info)
    {
        var title = info.State == TerminalState.Running ? info.Title : $"{info.Title} (ended)";
        var select = new Button
        {
            Name = $"Select-{info.Id}",
            Content = title,
            FontWeight = info.Selected ? FontWeight.SemiBold : FontWeight.Normal,
        };
        select.Click += (_, _) => Report(_service.Select(info.Id));
        var close = new Button { Name = $"Close-{info.Id}", Content = "×" };
        AutomationProperties.SetName(close, $"Close terminal {title}");
        close.Click += (_, _) => Report(_service.Close(info.Id));
        return new Border
        {
            Name = $"Tab-{info.Id}",
            Background = info.Selected ? new SolidColorBrush(Color.FromRgb(0x2D, 0x2D, 0x2D)) : null,
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { select, close } },
        };
    }

    /// <summary>A refused request is shown on the status line; a successful one changes the service and repaints through <see cref="OnServiceChanged"/>.</summary>
    private void Report<T>(OperationResult<T> result)
    {
        if (!result.IsSuccess)
        {
            _status.Text = result.Error!.Message;
        }
    }
}
