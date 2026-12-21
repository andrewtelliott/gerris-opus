using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Gerris.Core.Settings;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Diagnostics;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Session;
using Gerris.Desktop.Shell;
using Gerris.Engine;

namespace Gerris.Desktop;

public sealed partial class App : Application
{
    public GerrisEngine Engine { get; } = DesktopHost.CreateEngine();

    /// <summary>The editor appearance, loaded with the main window; null until then.</summary>
    internal EditorAppearanceController? Appearance { get; private set; }

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var shell = CreateMainWindow();
            shell.AttachSession(new SessionStore(Path.Combine(UserDataFolder.Path, "session.json")));
            InputLatencyProbe.AttachIfRequested(shell, Engine);
            var appearance = LoadAppearance();
            Appearance = appearance;
            appearance.Attach(shell.Editor);
            shell.Closed += (_, _) => appearance.Detach();
            desktop.MainWindow = shell;
            desktop.Exit += (_, _) => Engine.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>The window of the running app; <paramref name="dialogs"/> null means the real platform dialogs.</summary>
    internal ShellWindow CreateMainWindow(IShellDialogs? dialogs = null) => new(Engine, dialogs);

    /// <summary>Settings are per user, in <c>settings.json</c> under <see cref="UserDataFolder.Path"/>; a missing or invalid file leaves the defaults.</summary>
    private static EditorAppearanceController LoadAppearance()
    {
        var store = new SettingsStore(Path.Combine(UserDataFolder.Path, "settings.json"));
        return new EditorAppearanceController(store, store.Load(), SystemIsDark, () => FontManager.Current.SystemFonts.Select(font => font.Name));
    }

    private static bool SystemIsDark() =>
        Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
}
