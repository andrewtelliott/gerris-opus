using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Session;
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
            var window = CreateMainWindow();
            window.AttachSession(new SessionStore(SessionFilePath));
            desktop.MainWindow = window;
            desktop.Exit += (_, _) => Engine.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The window of the running app; <paramref name="dialogs"/> null means the real platform dialogs.</summary>
    internal ShellWindow CreateMainWindow(IShellDialogs? dialogs = null) => new(Engine, dialogs);

    private static string SessionFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Gerris", "session.json");
}
