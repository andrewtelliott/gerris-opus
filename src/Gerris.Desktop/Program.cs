using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Gerris.Engine;

namespace Gerris.Desktop;

public static class Program
{
    [STAThread]
    public static int Main(string[] args) => BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>().UsePlatformDetect();
}

/// <summary>Desktop composition: the same shared engine as headless, with the Avalonia UI in front of it.</summary>
public static class DesktopHost
{
    public static GerrisEngine CreateEngine() => GerrisEngine.Create(new EngineOptions(EngineHost.Desktop));
}

public sealed class App : Application
{
    public GerrisEngine Engine { get; } = DesktopHost.CreateEngine();

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new Window { Title = "Gerris", Width = 1200, Height = 800 };
            desktop.Exit += (_, _) => Engine.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
