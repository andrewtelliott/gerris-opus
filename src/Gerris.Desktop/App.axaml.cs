using System.Diagnostics;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Gerris.Core.Settings;
using Gerris.Desktop.Appearance;
using Gerris.Desktop.Dialogs;
using Gerris.Desktop.Diagnostics;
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
            StartShell(shell, new WindowShellDialogs(shell), Engine, desktop.Args?.FirstOrDefault(), new SessionStore(Path.Combine(UserDataFolder.Path, "session.json")));
            InputLatencyProbe.AttachIfRequested(shell);
            if (Environment.GetEnvironmentVariable("GERRIS_FIRST_FRAME") == "1")
            {
                shell.Opened += async (_, _) => await ReportFirstFrameAsync(shell);
            }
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

    /// <summary>
    /// Starts the window on the folder or file named on the command line, or else restores the saved session. A file opens
    /// in a tab with its folder as the workspace. A path that does not open is reported once the window is shown, and the
    /// app starts empty; the session is then neither restored nor saved.
    /// </summary>
    internal static void StartShell(ShellWindow shell, IShellDialogs dialogs, GerrisEngine engine, string? path, SessionStore session)
    {
        if (path is null)
        {
            shell.AttachSession(session);
            return;
        }

        var full = Path.GetFullPath(path);
        var file = File.Exists(full) ? Path.GetFileName(full) : null;
        var opened = engine.Workspaces.Open(file is null ? full : Path.GetDirectoryName(full)!);
        var error = opened.IsSuccess && file is not null ? shell.Tabs.Open(file).Error : opened.Error;
        if (error is not null)
        {
            shell.Opened += async (_, _) => await dialogs.ShowErrorAsync(error.Message);
        }
    }

    /// <summary>
    /// Writes one line, <c>GERRIS_FIRST_FRAME ticks=… freq=…</c>, once the window has been composed (the benchmark harness
    /// reads it). Stopwatch ticks are monotonic for the life of the process.
    /// </summary>
    private static async Task ReportFirstFrameAsync(ShellWindow shell)
    {
        var compositor = ElementComposition.GetElementVisual(shell)?.Compositor;
        if (compositor is not null)
        {
            await compositor.RequestCommitAsync();
            await compositor.RequestCommitAsync();
        }

        Console.WriteLine($"GERRIS_FIRST_FRAME ticks={Stopwatch.GetTimestamp()} freq={Stopwatch.Frequency}");
        Console.Out.Flush();
    }

    /// <summary>Settings are per user, in <c>settings.json</c> under <see cref="UserDataFolder.Path"/>; a missing or invalid file leaves the defaults.</summary>
    private static EditorAppearanceController LoadAppearance()
    {
        var store = new SettingsStore(Path.Combine(UserDataFolder.Path, "settings.json"));
        return new EditorAppearanceController(store, store.Load(), SystemIsDark, () => FontManager.Current.SystemFonts.Select(font => font.Name));
    }

    private static bool SystemIsDark() =>
        Current?.PlatformSettings?.GetColorValues().ThemeVariant == PlatformThemeVariant.Dark;
}
