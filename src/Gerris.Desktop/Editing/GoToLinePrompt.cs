using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;

namespace Gerris.Desktop.Editing;

/// <summary>
/// The go-to-line prompt: a small popup at the top of a <see cref="CodeEditor"/> with one text box. Enter goes to
/// the typed <see cref="GoToLine">line or line:column</see> and closes; input that is malformed or points outside
/// the document shows why underneath and stays open; Escape closes. Closing by key gives the keyboard back to the
/// text. It lives in the window's overlay layer, so it needs no native window and moves with the editor's window.
/// </summary>
internal sealed class GoToLinePrompt : Popup
{
    private readonly CodeEditor _editor;

    public GoToLinePrompt(CodeEditor editor)
    {
        Avalonia.Automation.AutomationProperties.SetName(Input, "Go to line");
        _editor = editor;
        Child = new FlyoutPresenter { Content = new StackPanel { Spacing = 6, Children = { Input, Error } } };
        PlacementTarget = editor;
        Placement = PlacementMode.AnchorAndGravity;
        PlacementAnchor = PopupAnchor.Top;
        PlacementGravity = PopupGravity.Bottom;
        VerticalOffset = 4;
        ShouldUseOverlayLayer = true;
        IsLightDismissEnabled = true;

        // Tunnel: Enter and Escape are the prompt's before the text box or anything around it interprets them.
        Input.AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);
        Input.TextChanging += (_, _) => ShowError(null);
        Closed += (_, _) => _editor.TextArea.Focus();

        // The box joins the visual tree when the popup's content is laid out, which is after Open returns.
        Input.AttachedToVisualTree += (_, _) => Input.Focus();
    }

    /// <summary>Raised after a jump that moved the caret, with the caret offset it left.</summary>
    public event Action<int>? Jumped;

    /// <summary>Where the target is typed.</summary>
    public TextBox Input { get; } = new() { PlaceholderText = "line or line:column", MinWidth = 220 };

    /// <summary>Why the last Enter did not navigate; hidden while there is nothing to say.</summary>
    public TextBlock Error { get; } = new()
    {
        IsVisible = false,
        Foreground = Brushes.IndianRed,
        TextWrapping = TextWrapping.Wrap,
        MaxWidth = 320,
    };

    /// <summary>Styles written for popups apply to this one.</summary>
    protected override Type StyleKeyOverride => typeof(Popup);

    /// <summary>Opens the prompt, empty, with the keyboard in its text box. Does nothing while the editor shows no document.</summary>
    public void ShowPrompt()
    {
        if (_editor.Session is null)
        {
            return;
        }

        Input.Text = string.Empty;
        ShowError(null);
        Open();
        Input.Focus();
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Accept();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Dismiss();
        }
    }

    private void Accept()
    {
        if (_editor.Session is not { } session)
        {
            Dismiss();
            return;
        }

        var target = GoToLine.Parse(Input.Text);
        var from = session.Selection.Caret;
        var error = target.IsSuccess ? session.GoTo(target.Value.Line, target.Value.Column).Error : target.Error;
        if (error is not null)
        {
            ShowError(error.Message);
            return;
        }

        Jumped?.Invoke(from);
        Dismiss();
        _editor.TextArea.Caret.BringCaretToView();
    }

    // Focus returns in the Closed handler, so every close, light dismiss included, gives it back.
    private void Dismiss() => Close();

    private void ShowError(string? message)
    {
        Error.Text = message;
        Error.IsVisible = message is not null;
    }
}
