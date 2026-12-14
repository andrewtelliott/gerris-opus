using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop;

public sealed partial class App : Application
{
    public GerrisEngine Engine { get; } = DesktopHost.CreateEngine();

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = CreateMainWindow();
            desktop.Exit += (_, _) => Engine.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal ShellWindow CreateMainWindow() => new(Engine);
}
