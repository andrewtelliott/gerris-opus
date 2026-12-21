using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Gerris.Core.Commands;
using Gerris.Desktop.Session;
using Gerris.Engine;
using Gerris.Mcp;

namespace Gerris.Desktop.Mcp;

/// <summary>
/// The MCP tool panel: shows whether the server runs, its endpoint and token file path (never the token), and the
/// workspace owner warning. The button runs <see cref="McpServerHost.ToggleCommand"/>, so it and the palette act alike.
/// </summary>
internal sealed class McpServerPanel : StackPanel
{
    private readonly GerrisEngine _engine;
    private readonly McpServerHost _host;
    private readonly WorkspaceOwnership _ownership;
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Name = "McpStatus" };
    private readonly ComboBox _profile = new() { Name = "McpProfile", ItemsSource = Enum.GetValues<McpProfile>(), Width = 140 };
    private readonly Button _toggle = new() { Name = "McpToggle", Margin = new Thickness(0, 4, 0, 0) };

    public McpServerPanel(GerrisEngine engine, McpServerHost host, WorkspaceOwnership ownership)
    {
        _engine = engine;
        _host = host;
        _ownership = ownership;
        Margin = new Thickness(8);
        Spacing = 6;
        _profile.SelectedItem = host.Profile;
        _profile.SelectionChanged += (_, _) =>
        {
            if (_profile.SelectedItem is McpProfile selected)
            {
                host.Profile = selected;
            }
        };
        Avalonia.Automation.AutomationProperties.SetName(_profile, "MCP profile");
        _toggle.Click += async (_, _) => await ToggleAsync();
        Children.Add(_status);
        Children.Add(_profile);
        Children.Add(_toggle);
        host.Changed += () => Dispatcher.UIThread.Post(Refresh);
        ownership.Changed += Refresh;
        Refresh();
    }

    private async Task ToggleAsync()
    {
        var result = await _engine.Commands.InvokeAsync(McpServerHost.ToggleCommand, null, CommandContext.Desktop, CancellationToken.None);
        if (!result.IsSuccess)
        {
            _status.Text = result.Error!.Message;
        }
    }

    private void Refresh()
    {
        _profile.IsEnabled = !_host.IsRunning;
        _toggle.Content = _host.IsRunning ? "Stop MCP server" : "Start MCP server";
        var lines = new List<string>();
        lines.Add(_host.IsRunning
            ? $"MCP server running at {_host.Endpoint} (profile {_host.Profile})."
            : "MCP server is off. Start it to let an MCP client use the open workspace.");
        if (_host.IsRunning)
        {
            lines.Add($"Token file: {_host.TokenPath}. Read the token from that file; it is not shown here.");
        }

        if (_ownership.Warning is { } warning)
        {
            lines.Add(warning);
        }

        _status.Text = string.Join("\n", lines);
    }
}
