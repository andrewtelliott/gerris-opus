using Avalonia;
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
    public static GerrisEngine CreateEngine(string? dataDirectory = null) =>
        GerrisEngine.Create(new EngineOptions(EngineHost.Desktop, DataDirectory: dataDirectory ?? UserDataFolder.Path));
}
