using System.Diagnostics;
using System.Globalization;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Rendering.Composition;
using Gerris.Desktop.Shell;

namespace Gerris.Desktop.Diagnostics;

/// <summary>
/// Keystroke latency probe for the benchmark harness (G-303). Attached only when <c>GERRIS_BENCH_INPUT</c> holds a
/// keystroke count and <c>GERRIS_BENCH_INPUT_FILE</c> names a file to type into; otherwise it does nothing.
/// </summary>
/// <remarks>
/// Each keystroke is a raw <see cref="InputElement.TextInputEvent"/> raised on the editor's text area, so it goes
/// through the same handlers as typed text. The next keystroke is sent only after the previous one has been
/// committed, so samples never overlap. "Presented" means the render thread has committed the composition
/// tree after the edit was applied on the UI thread (<see cref="Compositor.RequestCommitAsync"/>). It does not
/// mean the pixels reached the display: the commit precedes presentation, so the figure is a LOWER bound of
/// what the user sees. Vsync and compositor time (up to one refresh interval) come on top of it. Output lines
/// are <c>GERRIS_INPUT_MS &lt;ms&gt;</c> per keystroke and a final
/// <c>GERRIS_INPUT_DONE keys=N</c>. The process exits after the last keystroke.
/// </remarks>
internal static class InputLatencyProbe
{
    public const string KeysVariable = "GERRIS_BENCH_INPUT";
    public const string FileVariable = "GERRIS_BENCH_INPUT_FILE";

    /// <summary>Hooks the probe to the window's first <see cref="Window.Opened"/> when the environment asks for it.</summary>
    public static void AttachIfRequested(ShellWindow shell, Gerris.Engine.GerrisEngine engine)
    {
        if (!int.TryParse(Environment.GetEnvironmentVariable(KeysVariable), NumberStyles.None, CultureInfo.InvariantCulture, out var keys)
            || keys <= 0)
        {
            return;
        }

        var file = Environment.GetEnvironmentVariable(FileVariable);
        if (string.IsNullOrEmpty(file))
        {
            return;
        }

        shell.Opened += async (_, _) => await RunAsync(shell, engine, file, keys);
    }

    private static async Task RunAsync(ShellWindow shell, Gerris.Engine.GerrisEngine engine, string file, int keys)
    {
        var workspace = engine.Workspaces.Open(Path.GetDirectoryName(Path.GetFullPath(file))!);
        if (!workspace.IsSuccess)
        {
            Console.WriteLine($"GERRIS_INPUT_ERROR {workspace.Error.Message}");
            Console.Out.Flush();
            Environment.Exit(1);
            return;
        }

        var opened = shell.Tabs.Open(file);
        var compositor = ElementComposition.GetElementVisual(shell.Editor)?.Compositor;
        if (!opened.IsSuccess || compositor is null)
        {
            Console.WriteLine($"GERRIS_INPUT_ERROR {(opened.IsSuccess ? "no compositor" : opened.Error.Message)}");
            Console.Out.Flush();
            Environment.Exit(1);
            return;
        }

        var target = shell.Editor.TextArea;
        for (var i = 0; i < keys; i++)
        {
            var start = Stopwatch.GetTimestamp();
            target.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "a" });
            await compositor.RequestCommitAsync();
            Console.WriteLine($"GERRIS_INPUT_MS {Stopwatch.GetElapsedTime(start).TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture)}");
        }

        Console.WriteLine($"GERRIS_INPUT_DONE keys={keys}");
        Console.Out.Flush();
        Environment.Exit(0);
    }
}
