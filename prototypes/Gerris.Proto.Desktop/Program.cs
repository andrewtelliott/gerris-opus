using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Rendering.Composition;
using Avalonia.Themes.Fluent;
using Avalonia.Themes.Simple;

namespace Gerris.Proto.Desktop;

/// <summary>
/// G-004 prototype. Prints "GERRIS_FIRST_FRAME ..." once the main window's first composition batch has
/// been processed by the render thread, so an external harness can time spawn → first frame.
/// Options: --theme=simple|fluent, --exit-after-ms=N, --render=metal|opengl|software.
/// </summary>
internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var builder = AppBuilder.Configure<App>().UsePlatformDetect();
        var render = args.FirstOrDefault(a => a.StartsWith("--render=", StringComparison.Ordinal))?["--render=".Length..];
        if (render is not null)
        {
            var mode = render switch
            {
                "software" => AvaloniaNativeRenderingMode.Software,
                "opengl" => AvaloniaNativeRenderingMode.OpenGl,
                _ => AvaloniaNativeRenderingMode.Metal,
            };
            builder = builder.With(new AvaloniaNativePlatformOptions { RenderingMode = [mode] });
        }

        return builder.StartWithClassicDesktopLifetime(args);
    }
}

internal sealed class App : Application
{
    private static readonly string[] Args = Environment.GetCommandLineArgs();

    private static string? Option(string name) =>
        Args.FirstOrDefault(a => a.StartsWith($"--{name}=", StringComparison.Ordinal))?[(name.Length + 3)..];

    public override void Initialize()
    {
        Styles.Add(Option("theme") == "simple" ? new SimpleTheme() : new FluentTheme());
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new Window
            {
                Title = "Gerris prototype",
                Width = 1200,
                Height = 800,
                Content = new TextBlock { Text = "Gerris", Margin = new Thickness(16) },
            };
            window.Opened += async (_, _) =>
            {
                var compositor = ElementComposition.GetElementVisual(window)?.Compositor;
                if (compositor is not null)
                {
                    await compositor.RequestCommitAsync();
                    await compositor.RequestCommitAsync();
                }

                var sinceStart = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"GERRIS_FIRST_FRAME inprocMs={sinceStart:F1} arch={RuntimeInformation.ProcessArchitecture} " +
                    $"aot={!RuntimeFeature.IsDynamicCodeSupported} theme={Option("theme") ?? "fluent"} pid={Environment.ProcessId}"));
                Console.Out.Flush();

                if (int.TryParse(Option("exit-after-ms"), out var exitAfter))
                {
                    await Task.Delay(exitAfter);
                    desktop.Shutdown();
                }
            };
            desktop.MainWindow = window;
        }

        base.OnFrameworkInitializationCompleted();
    }
}

file static class RuntimeFeature
{
    public static bool IsDynamicCodeSupported => System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported;
}
