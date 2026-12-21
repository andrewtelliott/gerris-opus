using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;

namespace Gerris.Core.Settings;

/// <summary>Which UI theme the user asked for; <c>System</c> follows the operating system.</summary>
public enum ThemePreference
{
    System = 0,
    Light,
    Dark,
}

/// <summary>
/// One rejected setting. <paramref name="Field"/> is the JSON path below the root ("fontSize",
/// "syntaxColors.Keyword"); null means the whole file. <paramref name="Message"/> states the rule that was broken.
/// </summary>
public sealed record SettingsDiagnostic(string? Field, string Message)
{
    public override string ToString() => Field is null ? Message : $"{Field}: {Message}";
}

/// <summary>
/// User settings. Immutable: change with <c>with</c> and persist through <see cref="SettingsStore"/>. Equality compares
/// values, including the contents of both dictionaries.
/// </summary>
public sealed record EditorSettings
{
    public const double MinFontSize = 6;
    public const double MaxFontSize = 72;
    public const double DefaultFontSize = 13;
    public const int DefaultLanguageServerIdleTimeoutMinutes = 10;
    public const int MaxLanguageServerIdleTimeoutMinutes = 1440;
    public const int MaxFontFamilyLength = 200;

    internal const string FontFamilyRule = "must be a non-empty font name of at most 200 characters without control characters";
    internal const string ThemeRule = "must be \"system\", \"light\" or \"dark\"";
    internal const string ColorRule = "must map a highlight category name to a color written as #RRGGBB";
    internal const string SyntaxColorsRule = "must be an object mapping highlight category names to #RRGGBB colors";
    internal const string ReservedExtraRule = "is a built-in setting and cannot be stored as an extra field";
    internal const string IdleTimeoutRule = "must be a whole number of minutes from 0 (never shut down) to 1440";

    internal static readonly string FontSizeRule =
        string.Create(CultureInfo.InvariantCulture, $"must be a number from {MinFontSize} to {MaxFontSize}");

    // Declared before Default: static initializers run in textual order and Default's instance reads both.
    private static readonly ImmutableSortedDictionary<string, string> NoColors =
        ImmutableSortedDictionary.Create<string, string>(StringComparer.OrdinalIgnoreCase);

    private static readonly ImmutableSortedDictionary<string, JsonElement> NoExtra =
        ImmutableSortedDictionary.Create<string, JsonElement>(StringComparer.Ordinal);

    /// <summary>What a missing settings file means.</summary>
    public static EditorSettings Default { get; } = new();

    /// <summary>Editor font family (a comma-separated fallback list is allowed); null selects the host's built-in monospace font.</summary>
    public string? FontFamily { get; init; }

    /// <summary>Editor font size, <see cref="MinFontSize"/> to <see cref="MaxFontSize"/> inclusive.</summary>
    public double FontSize { get; init; } = DefaultFontSize;

    public ThemePreference Theme { get; init; } = ThemePreference.System;

    /// <summary>
    /// Minutes a language server may sit idle (no requests, no unsaved edits) before it is shut down; 0 means never.
    /// Its open documents stay open; the next request restarts the server and sends their current text.
    /// </summary>
    public int LanguageServerIdleTimeoutMinutes { get; init; } = DefaultLanguageServerIdleTimeoutMinutes;

    /// <summary>
    /// Syntax palette overrides: highlight category name (looked up ignoring case) to <c>#RRGGBB</c>. Names are not
    /// checked against the category list here; a consumer ignores names it does not know.
    /// </summary>
    public ImmutableSortedDictionary<string, string> SyntaxColors { get; init; } = NoColors;

    /// <summary>
    /// Free-form bag: every top-level JSON property that is not a built-in setting. Fields written by other versions
    /// or tools land here and are written back unchanged; hosts keep their own sections here (for example session
    /// state). Elements must outlive their <see cref="JsonDocument"/> (<see cref="JsonElement.Clone"/>).
    /// </summary>
    public ImmutableSortedDictionary<string, JsonElement> Extra { get; init; } = NoExtra;

    public static bool IsValidFontSize(double size) => size is >= MinFontSize and <= MaxFontSize;

    public static bool IsValidIdleTimeoutMinutes(int minutes) => minutes is >= 0 and <= MaxLanguageServerIdleTimeoutMinutes;

    public static bool IsValidFontFamily([NotNullWhen(true)] string? family)
    {
        if (string.IsNullOrWhiteSpace(family) || family.Length > MaxFontFamilyLength)
        {
            return false;
        }

        foreach (var c in family)
        {
            if (char.IsControl(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>True for exactly <c>#RRGGBB</c> (hex digits in either case).</summary>
    public static bool IsValidColor([NotNullWhen(true)] string? color)
    {
        if (color is not { Length: 7 } || color[0] != '#')
        {
            return false;
        }

        foreach (var c in color.AsSpan(1))
        {
            if (!char.IsAsciiHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The rules these settings break; empty when they can be saved.</summary>
    public IReadOnlyList<SettingsDiagnostic> Validate()
    {
        var problems = new List<SettingsDiagnostic>();
        if (FontFamily is not null && !IsValidFontFamily(FontFamily))
        {
            problems.Add(new SettingsDiagnostic(EditorSettingsJson.FontFamilyName, FontFamilyRule));
        }

        if (!IsValidFontSize(FontSize))
        {
            problems.Add(new SettingsDiagnostic(EditorSettingsJson.FontSizeName, FontSizeRule));
        }

        if (!Enum.IsDefined(Theme))
        {
            problems.Add(new SettingsDiagnostic(EditorSettingsJson.ThemeName, ThemeRule));
        }

        if (!IsValidIdleTimeoutMinutes(LanguageServerIdleTimeoutMinutes))
        {
            problems.Add(new SettingsDiagnostic($"{EditorSettingsJson.LanguageServerName}.{EditorSettingsJson.IdleTimeoutName}", IdleTimeoutRule));
        }

        foreach (var (category, color) in SyntaxColors)
        {
            if (string.IsNullOrWhiteSpace(category) || !IsValidColor(color))
            {
                problems.Add(new SettingsDiagnostic($"{EditorSettingsJson.SyntaxColorsName}.{category}", ColorRule));
            }
        }

        foreach (var name in Extra.Keys)
        {
            if (EditorSettingsJson.IsBuiltIn(name))
            {
                problems.Add(new SettingsDiagnostic(name, ReservedExtraRule));
            }
        }

        return problems;
    }

    public bool Equals(EditorSettings? other) =>
        other is not null
        && FontFamily == other.FontFamily
        && FontSize.Equals(other.FontSize)
        && Theme == other.Theme
        && LanguageServerIdleTimeoutMinutes == other.LanguageServerIdleTimeoutMinutes
        && SameEntries(SyntaxColors, other.SyntaxColors, static (left, right) => left == right)
        && SameEntries(Extra, other.Extra, JsonElement.DeepEquals);

    public override int GetHashCode() => HashCode.Combine(FontFamily, FontSize, Theme, LanguageServerIdleTimeoutMinutes, SyntaxColors.Count, Extra.Count);

    private static bool SameEntries<T>(ImmutableSortedDictionary<string, T> left, ImmutableSortedDictionary<string, T> right, Func<T, T, bool> same)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !same(value, other))
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// The settings file format: one UTF-8 JSON object. Reading is hand-written rather than source-generated so each
/// built-in field is validated on its own (a bad value costs only that field) and everything else is kept verbatim.
/// </summary>
internal static class EditorSettingsJson
{
    public const string FontFamilyName = "fontFamily";
    public const string FontSizeName = "fontSize";
    public const string ThemeName = "theme";
    public const string SyntaxColorsName = "syntaxColors";
    public const string LanguageServerName = "languageServer";
    public const string IdleTimeoutName = "idleTimeoutMinutes";

    // Hand-edited files may carry comments and trailing commas; comments are not written back.
    private static readonly JsonDocumentOptions ReadOptions = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // The relaxed encoder keeps non-ASCII font names readable; the output is a local file, never HTML.
    private static readonly JsonWriterOptions WriteOptions = new() { Indented = true, NewLine = "\n", Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static bool IsBuiltIn(string name) => name is FontFamilyName or FontSizeName or ThemeName or SyntaxColorsName or LanguageServerName;

    /// <summary>
    /// Reads file content. Never throws for bad content: an unusable file yields defaults and a file-level
    /// diagnostic, an invalid built-in value yields that field's default and a diagnostic naming it.
    /// </summary>
    public static EditorSettings Parse(ReadOnlyMemory<byte> utf8, List<SettingsDiagnostic> diagnostics)
    {
        if (utf8.Span.StartsWith(Encoding.UTF8.Preamble))
        {
            utf8 = utf8[Encoding.UTF8.Preamble.Length..];
        }

        if (utf8.Span.IndexOfAnyExcept(" \t\r\n"u8) < 0)
        {
            return EditorSettings.Default;
        }

        // Checked up front: JSON parsing does not validate string bytes, and an unknown field holding invalid
        // UTF-8 would otherwise be carried into Extra and make every later save fail.
        if (!Utf8.IsValid(utf8.Span))
        {
            diagnostics.Add(new SettingsDiagnostic(null, "The settings file is not UTF-8 text; defaults are used."));
            return EditorSettings.Default;
        }

        try
        {
            using var document = JsonDocument.Parse(utf8, ReadOptions);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                return Read(document.RootElement, diagnostics);
            }

            diagnostics.Add(new SettingsDiagnostic(null, "The settings file must contain a JSON object; defaults are used."));
            return EditorSettings.Default;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            // InvalidOperationException: a name or string holds an unpaired UTF-16 surrogate escape.
            diagnostics.Add(new SettingsDiagnostic(null, $"The settings file is not valid JSON ({exception.Message}); defaults are used."));
            return EditorSettings.Default;
        }
    }

    /// <summary>Encodes validated settings, ending with a newline.</summary>
    /// <exception cref="InvalidOperationException">An extra element is undefined or its document was disposed.</exception>
    /// <exception cref="ArgumentException">An extra element holds text that cannot be encoded.</exception>
    public static ArraySegment<byte> Serialize(EditorSettings settings)
    {
        var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer, WriteOptions))
        {
            writer.WriteStartObject();
            if (settings.FontFamily is { } family)
            {
                writer.WriteString(FontFamilyName, family);
            }

            writer.WriteNumber(FontSizeName, settings.FontSize);
            writer.WriteString(ThemeName, settings.Theme switch
            {
                ThemePreference.Light => "light",
                ThemePreference.Dark => "dark",
                _ => "system",
            });
            writer.WriteStartObject(LanguageServerName);
            writer.WriteNumber(IdleTimeoutName, settings.LanguageServerIdleTimeoutMinutes);
            writer.WriteEndObject();
            if (!settings.SyntaxColors.IsEmpty)
            {
                writer.WriteStartObject(SyntaxColorsName);
                foreach (var (category, color) in settings.SyntaxColors)
                {
                    writer.WriteString(category, color);
                }

                writer.WriteEndObject();
            }

            foreach (var (name, value) in settings.Extra)
            {
                writer.WritePropertyName(name);
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        buffer.WriteByte((byte)'\n');
        return new ArraySegment<byte>(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private static EditorSettings Read(JsonElement root, List<SettingsDiagnostic> diagnostics)
    {
        string? fontFamily = null;
        var fontSize = EditorSettings.DefaultFontSize;
        var theme = ThemePreference.System;
        var idleTimeoutMinutes = EditorSettings.DefaultLanguageServerIdleTimeoutMinutes;
        var colors = EditorSettings.Default.SyntaxColors.ToBuilder();
        var extra = EditorSettings.Default.Extra.ToBuilder();
        foreach (var property in root.EnumerateObject())
        {
            var value = property.Value;
            switch (property.Name)
            {
                case FontFamilyName:
                    fontFamily = (value.ValueKind == JsonValueKind.String && value.GetString() is { } family && EditorSettings.IsValidFontFamily(family))
                        ? family
                        : Rejected<string?>(FontFamilyName, EditorSettings.FontFamilyRule, null);
                    break;
                case FontSizeName:
                    fontSize = (value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var size) && EditorSettings.IsValidFontSize(size))
                        ? size
                        : Rejected(FontSizeName, EditorSettings.FontSizeRule, EditorSettings.DefaultFontSize);
                    break;
                case ThemeName:
                    theme = (value.ValueKind == JsonValueKind.String && ParseTheme(value.GetString()) is { } parsed)
                        ? parsed
                        : Rejected(ThemeName, EditorSettings.ThemeRule, ThemePreference.System);
                    break;
                case LanguageServerName:
                    idleTimeoutMinutes = ReadIdleTimeoutMinutes(value, diagnostics);
                    break;
                case SyntaxColorsName:
                    colors.Clear();
                    if (value.ValueKind != JsonValueKind.Object)
                    {
                        diagnostics.Add(new SettingsDiagnostic(SyntaxColorsName, EditorSettings.SyntaxColorsRule));
                        break;
                    }

                    foreach (var entry in value.EnumerateObject())
                    {
                        if (!string.IsNullOrWhiteSpace(entry.Name) && entry.Value.ValueKind == JsonValueKind.String && entry.Value.GetString() is { } color && EditorSettings.IsValidColor(color))
                        {
                            colors[entry.Name] = color;
                        }
                        else
                        {
                            diagnostics.Add(new SettingsDiagnostic($"{SyntaxColorsName}.{entry.Name}", EditorSettings.ColorRule));
                        }
                    }

                    break;
                default:
                    extra[property.Name] = value.Clone();
                    break;
            }
        }

        return new EditorSettings
        {
            FontFamily = fontFamily,
            FontSize = fontSize,
            Theme = theme,
            LanguageServerIdleTimeoutMinutes = idleTimeoutMinutes,
            SyntaxColors = colors.ToImmutable(),
            Extra = extra.ToImmutable(),
        };

        T Rejected<T>(string field, string rule, T fallback)
        {
            diagnostics.Add(new SettingsDiagnostic(field, rule));
            return fallback;
        }
    }

    // The section is an object; a missing or invalid idleTimeoutMinutes costs only that value.
    private static int ReadIdleTimeoutMinutes(JsonElement section, List<SettingsDiagnostic> diagnostics)
    {
        if (section.ValueKind != JsonValueKind.Object)
        {
            diagnostics.Add(new SettingsDiagnostic(LanguageServerName, $"must be an object containing {IdleTimeoutName}"));
            return EditorSettings.DefaultLanguageServerIdleTimeoutMinutes;
        }

        if (!section.TryGetProperty(IdleTimeoutName, out var value))
        {
            return EditorSettings.DefaultLanguageServerIdleTimeoutMinutes;
        }

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var minutes) && EditorSettings.IsValidIdleTimeoutMinutes(minutes))
        {
            return minutes;
        }

        diagnostics.Add(new SettingsDiagnostic($"{LanguageServerName}.{IdleTimeoutName}", EditorSettings.IdleTimeoutRule));
        return EditorSettings.DefaultLanguageServerIdleTimeoutMinutes;
    }

    private static ThemePreference? ParseTheme(string? text) => text?.ToLowerInvariant() switch
    {
        "system" => ThemePreference.System,
        "light" => ThemePreference.Light,
        "dark" => ThemePreference.Dark,
        _ => null,
    };
}
