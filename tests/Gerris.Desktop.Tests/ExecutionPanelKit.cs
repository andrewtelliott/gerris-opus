using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Gerris.Desktop.Build;
using Gerris.Desktop.Testing;
using Gerris.Engine;
using Gerris.TestKit;

namespace Gerris.Desktop.Tests;

/// <summary>
/// Shared setup for the build and test panel tests: an engine on a temp workspace whose <c>.gerris/execution.json</c>
/// declares the given commands. Each test calls <see cref="Show{T}"/> inside one <see cref="UiSession.RunAsync"/> body, so
/// the panel's dispatcher and its posted work stay on the same headless app, and calls <see cref="CloseWindows"/> at the end
/// of that body. Commands run the in-repo fake process.
/// </summary>
internal sealed class ExecutionPanelKit : IDisposable
{
    private readonly TempWorkspace _temp = TempWorkspace.Create();
    private readonly List<Window> _windows = [];

    internal ExecutionPanelKit(string commandsJson, bool trusted = true)
    {
        _temp.CreateDirectory("data");
        _temp.WriteText("proj/.gerris/execution.json", "{ \"version\": 1, \"commands\": [" + commandsJson + "] }");
        Engine = GerrisEngine.Create(new EngineOptions(EngineHost.Headless, DataDirectory: _temp.PathOf("data")));
        BuildCommands.Register(Engine);
        TestCommands.Register(Engine);
        Workspace = Engine.Workspaces.Open(_temp.PathOf("proj")).Value;
        if (trusted)
        {
            Engine.Trust!.Grant(Workspace.Root);
        }
    }

    internal GerrisEngine Engine { get; }

    internal Gerris.Core.Workspaces.Workspace Workspace { get; }

    /// <summary>A declared command running the fake process with the given operations.</summary>
    internal static string Command(string id, string kind, params string[] operations) =>
        "{ \"id\": " + Json(id) + ", \"kind\": " + Json(kind) + ", \"description\": " + Json(id + " command")
        + ", \"executable\": " + Json(FakeProcess.ExecutablePath) + ", \"args\": [" + string.Join(", ", operations.Select(Json)) + "] }";

    internal static string Json(string text) => JsonSerializer.Serialize(text);

    /// <summary>Creates the panel and shows it in a window. Call only on the UI thread, inside a <see cref="UiSession.RunAsync"/> body.</summary>
    internal T Show<T>(Func<T> create) where T : Control
    {
        var panel = create();
        var window = new Window { Width = 640, Height = 320, Content = panel };
        window.Show();
        _windows.Add(window);
        return panel;
    }

    /// <summary>Closes the windows shown so far. Call on the UI thread at the end of the test body.</summary>
    internal void CloseWindows()
    {
        foreach (var window in _windows)
        {
            window.Close();
        }

        _windows.Clear();
    }

    internal static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    internal static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    public void Dispose()
    {
        Engine.Dispose();
        _temp.Dispose();
    }
}
