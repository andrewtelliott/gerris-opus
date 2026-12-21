using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Gerris.Core.Settings;
using Gerris.Desktop.Appearance;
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
            var appearance = LoadAppearance();
            Appearance = appearance;
            appearance.Attach(shell.Editor);
            shell.Closed += (_, _) => appearance.Detach();
            desktop.MainWindow = shell;
            desktop.Exit += (_, _) => Engine.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal ShellWindow CreateMainWindow() => new(Engine);

    /// <summary>Settings are per user, in <c>~/.gerris/settings.json</c>; a missing or invalid file leaves the defaults.</summary>
    private static EditorAppearanceController LoadAppearance()
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".gerris", "settings.json");
        var store = new SettingsStore(path);
        return new EditorAppearanceController(store, store.Load(), SystemIsDark, () => FontManager.Current.SystemFonts.Select(font => font.Name));
    }

    private static bool SystemIsDark() =>
        Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
}
