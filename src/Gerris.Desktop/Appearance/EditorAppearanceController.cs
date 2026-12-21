using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using Gerris.Core.Results;
using Gerris.Core.Settings;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Appearance;

/// <summary>
/// The user's editor appearance while the app runs. A change is saved through <see cref="SettingsStore"/> first and
/// shown only once saved: a refused change leaves the file, <see cref="Current"/> and the editor as they were.
/// While attached, a change of the platform's colors re-resolves the appearance, so <see cref="ThemePreference.System"/>
/// follows the system.
/// </summary>
internal sealed class EditorAppearanceController
{
    private readonly SettingsStore _store;
    private readonly Func<bool> _systemIsDark;
    private readonly Func<IEnumerable<string>> _installedFonts;
    private CodeEditor? _editor;
    private IPlatformSettings? _platform;
    private EventHandler<PlatformColorValues>? _colorValuesChanged;

    /// <param name="load">The settings as loaded from <paramref name="store"/>, with what was wrong with the file.</param>
    /// <param name="systemIsDark">Whether the platform's theme is dark; read whenever the theme is resolved.</param>
    /// <param name="installedFonts">The font family names the system has installed.</param>
    public EditorAppearanceController(SettingsStore store, SettingsLoad load, Func<bool> systemIsDark, Func<IEnumerable<string>> installedFonts)
    {
        _store = store;
        _systemIsDark = systemIsDark;
        _installedFonts = installedFonts;
        Settings = load.Settings;
        LoadDiagnostics = load.Diagnostics;
        Current = Resolve();
    }

    public EditorSettings Settings { get; private set; }

    /// <summary>The appearance the editor shows.</summary>
    public EditorAppearance Current { get; private set; }

    /// <summary>What was wrong with the settings file when it was loaded; empty when it was read cleanly or is missing.</summary>
    public IReadOnlyList<SettingsDiagnostic> LoadDiagnostics { get; }

    /// <summary>Shows the current appearance in <paramref name="editor"/> and every later change there, until <see cref="Detach"/>.</summary>
    public void Attach(CodeEditor editor)
    {
        _editor = editor;
        ApplyTheme();
        editor.Apply(Current);
        _platform = Application.Current?.PlatformSettings;
        if (_platform is not null)
        {
            _colorValuesChanged = (_, _) => OnSystemColorValuesChanged();
            _platform.ColorValuesChanged += _colorValuesChanged;
        }
    }

    /// <summary>Stops following the platform's colors and the editor. Called when the main window closes.</summary>
    public void Detach()
    {
        if (_platform is not null && _colorValuesChanged is not null)
        {
            _platform.ColorValuesChanged -= _colorValuesChanged;
        }

        _platform = null;
        _colorValuesChanged = null;
        _editor = null;
    }

    /// <summary>Sets the editor font. A name that is not installed is kept and falls back to the built-in monospace faces when shown.</summary>
    public OperationResult<Unit> SetFontFamily(string? family) => Update(Settings with { FontFamily = family });

    /// <summary>Sets the font size; a size outside <see cref="EditorSettings.MinFontSize"/> to <see cref="EditorSettings.MaxFontSize"/> is refused.</summary>
    public OperationResult<Unit> SetFontSize(double size) => Update(Settings with { FontSize = size });

    public OperationResult<Unit> SetTheme(ThemePreference theme) => Update(Settings with { Theme = theme });

    /// <summary>Re-resolves the appearance after the platform's colors changed; an explicit light or dark theme resolves to itself.</summary>
    internal void OnSystemColorValuesChanged()
    {
        Current = Resolve();
        _editor?.Apply(Current);
    }

    private OperationResult<Unit> Update(EditorSettings next)
    {
        var saved = _store.Save(next);
        if (!saved.IsSuccess)
        {
            return saved;
        }

        Settings = next;
        Current = Resolve();
        ApplyTheme();
        _editor?.Apply(Current);
        return saved;
    }

    private EditorAppearance Resolve() => EditorAppearance.Resolve(Settings, _systemIsDark(), _installedFonts());

    /// <summary>The application's own controls follow the same theme; System leaves them to the platform.</summary>
    private void ApplyTheme()
    {
        if (Application.Current is { } app)
        {
            app.RequestedThemeVariant = Settings.Theme switch
            {
                ThemePreference.Light => ThemeVariant.Light,
                ThemePreference.Dark => ThemeVariant.Dark,
                _ => ThemeVariant.Default,
            };
        }
    }
}
