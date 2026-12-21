using Avalonia;
using Avalonia.Styling;
using Gerris.Core.Results;
using Gerris.Core.Settings;
using Gerris.Desktop.Editing;

namespace Gerris.Desktop.Appearance;

/// <summary>
/// The user's editor appearance while the app runs. A change is saved through <see cref="SettingsStore"/> first and
/// shown only once saved: a refused change leaves the file, <see cref="Current"/> and the editor as they were.
/// </summary>
internal sealed class EditorAppearanceController
{
    private readonly SettingsStore _store;
    private readonly Func<bool> _systemIsDark;
    private readonly Func<IEnumerable<string>> _installedFonts;
    private CodeEditor? _editor;

    /// <param name="settings">The settings as loaded from <paramref name="store"/>.</param>
    /// <param name="systemIsDark">Whether the platform's theme is dark; read whenever the theme is resolved.</param>
    /// <param name="installedFonts">The font family names the system has installed.</param>
    public EditorAppearanceController(SettingsStore store, EditorSettings settings, Func<bool> systemIsDark, Func<IEnumerable<string>> installedFonts)
    {
        _store = store;
        _systemIsDark = systemIsDark;
        _installedFonts = installedFonts;
        Settings = settings;
        Current = Resolve();
    }

    public EditorSettings Settings { get; private set; }

    /// <summary>The appearance the editor shows.</summary>
    public EditorAppearance Current { get; private set; }

    /// <summary>Shows the current appearance in <paramref name="editor"/> and every later change there.</summary>
    public void Attach(CodeEditor editor)
    {
        _editor = editor;
        ApplyTheme();
        editor.Apply(Current);
    }

    /// <summary>Sets the editor font. A name that is not installed is kept and falls back to the built-in monospace faces when shown.</summary>
    public OperationResult<Unit> SetFontFamily(string? family) => Update(Settings with { FontFamily = family });

    /// <summary>Sets the font size; a size outside <see cref="EditorSettings.MinFontSize"/> to <see cref="EditorSettings.MaxFontSize"/> is refused.</summary>
    public OperationResult<Unit> SetFontSize(double size) => Update(Settings with { FontSize = size });

    public OperationResult<Unit> SetTheme(ThemePreference theme) => Update(Settings with { Theme = theme });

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
