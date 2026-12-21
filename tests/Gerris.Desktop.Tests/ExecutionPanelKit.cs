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
/// declares the given commands, panels hosted in a window, and bounded waits. Commands run the in-repo fake process.
/// </summary>
internal sealed class ExecutionPanelKit : IDisposable
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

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

    /// <summary>Creates the panel on the UI thread and shows it in a window that the kit closes on dispose.</summary>
    internal T Show<T>(Func<T> create) where T : Control
    {
        T? panel = null;
        UiSession.Run(() =>
        {
            panel = create();
            var window = new Window { Width = 640, Height = 320, Content = panel };
            window.Show();
            _windows.Add(window);
            UiSession.Pump();
        });
        return panel!;
    }

    /// <summary>Polls on the UI thread until the condition holds. Used where the panel completes work on a background task that has no handle.</summary>
    internal static void WaitUntil(Func<bool> condition, string because)
    {
        var deadline = DateTime.UtcNow + Limit;
        while (true)
        {
            var met = false;
            UiSession.Run(() =>
            {
                UiSession.Pump();
                met = condition();
            });
            if (met)
            {
                return;
            }

            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail(because);
            }

            Thread.Sleep(5);
        }
    }

    internal static T Named<T>(Control root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    internal static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    public void Dispose()
    {
        foreach (var window in _windows)
        {
            UiSession.Run(window.Close);
        }

        Engine.Dispose();
        _temp.Dispose();
    }
}
